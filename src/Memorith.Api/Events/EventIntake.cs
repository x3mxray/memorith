using System.Diagnostics;
using System.Text.Json.Nodes;
using Memorith.Core.Guests;
using Memorith.Core.Intake;
using Memorith.Core.Messages;
using Memorith.Core.Signals;
using Memorith.Core.Tenancy;
using Memorith.Infrastructure.Persistence;

namespace Memorith.Api.Events;

/// <summary>
/// Intake of a validated batch for one tenant:
/// <list type="number">
/// <item>Consent gate first, so nothing about a non-consenting shopper is stored (not even the guest).</item>
/// <item>In one transaction: resolve or create each guest, store each signal idempotently
/// (<see cref="ISignalWriter"/>) and publish <see cref="SignalReceived"/> for each new signal through the
/// outbox; then commit (<see cref="IUnitOfWork"/>).</item>
/// </list>
/// </summary>
/// <remarks>
/// The database connection retries transient failures (Aspire's Npgsql execution strategy). A user
/// transaction must then run inside the strategy, and a retry must start clean, so each attempt gets its
/// own DI scope: a fresh <see cref="MemorithDbContext"/> and a fresh outbox with no envelopes left over from
/// a failed attempt. A retry after an ambiguous commit is harmless: the signals are then duplicates and
/// publish nothing.
/// </remarks>
internal sealed class EventIntake(
    IServiceScopeFactory scopeFactory,
    MemorithDbContext db,
    IConsentProvider consent,
    EventsTelemetry telemetry,
    TimeProvider clock)
{
    public const string Source = "api";
    public const string ReasonNoConsent = "no_consent";
    public const string ReasonGuestErased = "guest_erased";

    /// <param name="tenantId">The caller's tenant.</param>
    /// <param name="events">The validated events.</param>
    /// <param name="kinds">Each event's signal kind, resolved by <see cref="EventKinds.Resolve"/> (aliases applied).</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public async Task<EventsAcceptedResponse> IngestAsync(
        Guid tenantId, IReadOnlyList<EventRequest> events, IReadOnlyList<SignalKind> kinds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(kinds);
        if (kinds.Count != events.Count)
        {
            throw new ArgumentException("One kind per event is needed.", nameof(kinds));
        }

        using var activity = EventsTelemetry.ActivitySource.StartActivity("events.ingest");
        activity?.SetTag("memorith.tenant_id", tenantId);
        activity?.SetTag("memorith.events.count", events.Count);
        telemetry.RecordBatch(events.Count);

        var receivedAt = clock.GetUtcNow();
        var results = new EventResult?[events.Count];
        var admitted = new List<(int Index, EventRequest Event, SignalKind Kind)>(events.Count);
        for (var i = 0; i < events.Count; i++)
        {
            var e = events[i];
            var granted = await consent.IsGrantedAsync(
                new ConsentQuery(tenantId, EventRequest.ToIdentityKind(e.GuestRefKind), e.GuestRef!, ConsentPurpose.Personalization, e.Consent?.Personalization),
                cancellationToken).ConfigureAwait(false);
            if (granted)
            {
                admitted.Add((i, e, kinds[i]));
            }
            else
            {
                results[i] = new EventResult(e.EventId!, EventOutcome.Dropped, ReasonNoConsent);
            }
        }

        if (admitted.Count > 0)
        {
            var strategy = db.Database.CreateExecutionStrategy();
            var stored = await strategy.ExecuteAsync(
                (Intake: this, TenantId: tenantId, Admitted: admitted, ReceivedAt: receivedAt),
                static (_, state, ct) => state.Intake.StoreAsync(state.TenantId, state.Admitted, state.ReceivedAt, ct),
                verifySucceeded: null,
                cancellationToken).ConfigureAwait(false);
            foreach (var (index, result) in stored)
            {
                results[index] = result;
            }
        }

        var final = results.Select(r => r!).ToList();
        for (var i = 0; i < final.Count; i++)
        {
            telemetry.Record(kinds[i], final[i].Outcome, final[i].Reason);
        }

        var response = new EventsAcceptedResponse(
            final.Count(r => r.Outcome == EventOutcome.Accepted),
            final.Count(r => r.Outcome == EventOutcome.Duplicate),
            final.Count(r => r.Outcome == EventOutcome.Dropped),
            final);
        activity?.SetTag("memorith.events.accepted", response.Accepted);
        activity?.SetTag("memorith.events.duplicates", response.Duplicates);
        activity?.SetTag("memorith.events.dropped", response.Dropped);
        return response;
    }

    private async Task<List<(int Index, EventResult Result)>> StoreAsync(
        Guid tenantId,
        List<(int Index, EventRequest Event, SignalKind Kind)> admitted,
        DateTimeOffset receivedAt,
        CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var services = scope.ServiceProvider;
        services.GetRequiredService<TenantContext>().SetTenant(tenantId);
        var attemptDb = services.GetRequiredService<MemorithDbContext>();
        var guests = services.GetRequiredService<IGuestResolver>();
        var signals = services.GetRequiredService<ISignalWriter>();
        var publisher = services.GetRequiredService<IMessagePublisher>();

        // Opened here so guest resolution, signal writes and outbox envelopes share it; CommitAsync commits it.
        await attemptDb.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var results = new List<(int, EventResult)>(admitted.Count);
        var resolved = new Dictionary<(IdentityKind, string), GuestResolution>();
        foreach (var (index, e, kind) in admitted)
        {
            var refKind = EventRequest.ToIdentityKind(e.GuestRefKind);
            var guestRef = e.GuestRef!.Trim();
            if (!resolved.TryGetValue((refKind, guestRef), out var guest))
            {
                guest = await guests.ResolveAsync(tenantId, refKind, guestRef, receivedAt, cancellationToken).ConfigureAwait(false);
                resolved[(refKind, guestRef)] = guest;
            }

            if (guest.Status != GuestStatus.Active)
            {
                results.Add((index, new EventResult(e.EventId!, EventOutcome.Dropped, ReasonGuestErased)));
                continue;
            }

            var signal = new Signal(
                Guid.CreateVersion7(receivedAt),
                tenantId,
                guest.GuestId,
                kind,
                e.EventId!,
                Source,
                BuildPayload(e),
                e.OccurredAt?.ToUniversalTime() ?? receivedAt,
                receivedAt);

            var write = await signals.WriteAsync(signal, cancellationToken).ConfigureAwait(false);
            if (write.Inserted)
            {
                await publisher.PublishAsync(new SignalReceived(tenantId, guest.GuestId, signal.Id, signal.Kind, signal.OccurredAt)).ConfigureAwait(false);
                results.Add((index, new EventResult(e.EventId!, EventOutcome.Accepted)));
            }
            else
            {
                results.Add((index, new EventResult(e.EventId!, EventOutcome.Duplicate)));
            }
        }

        await services.GetRequiredService<IUnitOfWork>().CommitAsync(cancellationToken).ConfigureAwait(false);
        Activity.Current?.AddEvent(new ActivityEvent("events.committed"));
        return results;
    }

    /// <summary>
    /// The stored <c>signal.payload</c>: <c>{"data":{...},"text":"...","sessionId":"...","emailSha256":"..."}</c>
    /// (absent members omitted). No plain email address is ever stored.
    /// </summary>
    internal static string BuildPayload(EventRequest e)
    {
        var payload = new JsonObject();
        if (e.Data is { } data)
        {
            var copy = data.DeepClone();
            EmailScrubber.Scrub(copy);
            payload["data"] = copy;
        }

        if (!string.IsNullOrWhiteSpace(e.Text))
        {
            payload["text"] = EmailScrubber.RedactText(e.Text);
        }

        if (!string.IsNullOrWhiteSpace(e.SessionId))
        {
            payload["sessionId"] = e.SessionId;
        }

        if (!string.IsNullOrWhiteSpace(e.Email))
        {
            payload["emailSha256"] = EmailHash.Compute(e.Email);
        }

        return payload.ToJsonString();
    }
}
