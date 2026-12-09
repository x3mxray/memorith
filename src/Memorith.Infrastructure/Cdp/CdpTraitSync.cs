using System.Diagnostics;
using System.Text.Json;
using Memorith.Core.Behaviour;
using Memorith.Core.Cdp;
using Memorith.Core.Guests;
using Memorith.Core.Memory;
using Memorith.Core.Verticals;
using Memorith.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Memorith.Infrastructure.Cdp;

/// <summary>
/// The CDP Sync Worker (architecture §6.2, ADR-0018): projects a guest's memory into <c>memory*</c> traits through the
/// pack's trait map (<see cref="CdpTraitProjector"/>), compares them with <c>cdp_sync_state</c>, and calls the tenant's
/// sinks (<c>Cdp:Sinks</c>) only when they changed. A key whose fact was deleted or superseded is sent as removed.
/// </summary>
/// <remarks>
/// <para>Runs in the guest's partition, inside the handler's transaction. That transaction is shared with the
/// profile update, which handles the same <c>MemoryChanged</c>, so a CDP failure never throws. It is recorded on
/// <c>cdp_sync_state</c> with a backoff, and <see cref="CdpSyncRetryTimer"/> publishes <c>CdpSyncDue</c> when it is
/// due.</para>
/// <para>A refused personalization or profiling consent projects an empty snapshot, so CDP loses every key. Merged,
/// erasing and erased guests are skipped; erasure belongs to T5.1. Synthetic (persona) guests are never synced.</para>
/// </remarks>
public sealed partial class CdpTraitSync(
    IOptions<CdpSyncOptions> options,
    IVerticalPackProvider packs,
    IEnumerable<ICdpTraitSink> sinks,
    CdpTraitSettings settings,
    CdpSyncTelemetry telemetry,
    TimeProvider clock,
    ILogger<CdpTraitSync> logger)
{
    private readonly Dictionary<string, ICdpTraitSink> _sinks = sinks.ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);

    /// <summary>Syncs <paramref name="guestId"/>'s traits on <paramref name="db"/> (the handler's transaction); returns the outcome tag.</summary>
    public async Task<string> SyncAsync(Guid tenantId, Guid guestId, string trigger, MemorithDbContext db, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        using var activity = CdpSyncTelemetry.ActivitySource.StartActivity("cdp.sync");
        activity?.SetTag("memorith.tenant_id", tenantId);
        activity?.SetTag("memorith.guest_id", guestId);
        activity?.SetTag("memorith.cdp.trigger", trigger);
        var outcome = await SyncCoreAsync(tenantId, guestId, db, activity, cancellationToken).ConfigureAwait(false);
        activity?.SetTag("memorith.cdp.outcome", outcome);
        telemetry.Run(outcome, trigger);
        return outcome;
    }

    private async Task<string> SyncCoreAsync(Guid tenantId, Guid guestId, MemorithDbContext db, Activity? activity, CancellationToken ct)
    {
        var sinkNames = options.Value.SinksFor(tenantId);
        if (sinkNames.Count == 0)
        {
            return "no_sinks";
        }

        var guest = await db.Guests.AsNoTracking().FirstOrDefaultAsync(g => g.Id == guestId, ct).ConfigureAwait(false);
        if (guest is null || guest.MergedInto is not null || guest.Status != GuestStatus.Active)
        {
            return "guest_inactive";
        }

        if (guest.IsSynthetic)
        {
            return "synthetic";
        }

        var now = clock.GetUtcNow();
        var snapshot = await ProjectAsync(tenantId, guestId, db, now, ct).ConfigureAwait(false);
        var hash = snapshot.Hash(sinkNames);
        var state = await db.CdpSyncStates.FirstOrDefaultAsync(s => s.TenantId == tenantId && s.GuestId == guestId, ct).ConfigureAwait(false);
        activity?.SetTag("memorith.cdp.traits", snapshot.Values.Count);

        if (state is null && snapshot.IsEmpty)
        {
            return "empty";
        }

        if (state is not null && state.TraitsHash == hash && state.Status == CdpSyncStatus.Synced)
        {
            return "unchanged";
        }

        var previousKeys = state is null ? [] : Keys(state.Traits);
        var removed = previousKeys.Where(k => !snapshot.Values.ContainsKey(k)).Order(StringComparer.Ordinal).ToList();
        if (state is not null && state.TraitsHash is null && snapshot.IsEmpty)
        {
            // Never synced (an earlier attempt failed or found no target) and now nothing to send: forget the attempt.
            db.CdpSyncStates.Remove(state);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return "empty";
        }

        var target = await TargetAsync(guestId, db, ct).ConfigureAwait(false);
        var write = new CdpTraitWrite(tenantId, guestId, target, snapshot.Values, removed);

        state ??= db.CdpSyncStates.Add(new CdpSyncState(tenantId, guestId, now)).Entity;
        var written = 0;
        var noTarget = 0;
        string? failure = null;
        foreach (var name in sinkNames)
        {
            if (!_sinks.TryGetValue(name, out var sink))
            {
                failure = $"sink '{name}' is not registered";
                telemetry.Write(name, "failed");
                continue;
            }

            try
            {
                switch (await sink.WriteAsync(write, ct).ConfigureAwait(false))
                {
                    case CdpSinkOutcome.Written:
                        written++;
                        telemetry.Write(sink.Name, "written");
                        break;
                    case CdpSinkOutcome.NoTarget:
                        noTarget++;
                        telemetry.Write(sink.Name, "no_target");
                        break;
                    default:
                        failure ??= $"{sink.Name}: CDP does not know the guest yet";
                        telemetry.Write(sink.Name, "retry_later");
                        break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // A CDP outage or a rejected write must not roll back the profile update in the same transaction.
                failure = $"{sink.Name}: {ex.GetType().Name}: {ex.Message}";
                telemetry.Write(sink.Name, "failed");
                LogSinkFailed(logger, ex, sink.Name, guestId, tenantId);
            }
        }

        string outcome;
        if (failure is not null)
        {
            var delay = Backoff(state.Attempts);
            state.MarkFailed(failure, now + delay, now);
            outcome = "failed";
        }
        else if (written == 0 && noTarget > 0)
        {
            state.MarkNoTarget(now);
            outcome = "no_target";
        }
        else
        {
            state.MarkSynced(snapshot.ToJson(), hash, string.Join(',', sinkNames), now);
            outcome = "synced";
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        LogSynced(logger, guestId, tenantId, outcome, snapshot.Values.Count, removed.Count);
        return outcome;
    }

    private async Task<CdpTraitSnapshot> ProjectAsync(Guid tenantId, Guid guestId, MemorithDbContext db, DateTimeOffset now, CancellationToken ct)
    {
        // Privacy (§13): a refused personalization or profiling consent means no traits in CDP.
        var refused = await db.Consents.AnyAsync(
            c => c.GuestId == guestId && !c.Granted && (c.Purpose == ConsentPurpose.Personalization || c.Purpose == ConsentPurpose.Profiling),
            ct).ConfigureAwait(false);
        var pack = packs.Get(tenantId);
        if (refused || pack.CdpTraits.Count == 0)
        {
            return CdpTraitSnapshot.Empty;
        }

        var facts = await db.MemoryFacts.AsNoTracking()
            .Where(f => f.TenantId == tenantId && f.GuestId == guestId && f.Status == FactStatus.Active)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var aggregates = pack.CdpTraits.Any(t => t.Source == CdpTraitSource.Aggregate)
            ? await db.BehaviourAggregates.AsNoTracking().Where(a => a.TenantId == tenantId && a.GuestId == guestId).ToListAsync(ct).ConfigureAwait(false)
            : [];
        return CdpTraitProjector.Project(facts, aggregates, now, CdpTraitProjectionSettings.For(pack, options.Value.Traits.Prefix, settings.HalfLives));
    }

    /// <summary>The guest's most recent browser id and CDP guest ref.</summary>
    private static async Task<CdpTraitTarget> TargetAsync(Guid guestId, MemorithDbContext db, CancellationToken ct)
    {
        var links = await db.IdentityLinks.AsNoTracking()
            .Where(l => l.GuestId == guestId && (l.Kind == IdentityKind.BrowserId || l.Kind == IdentityKind.CdpGuestRef))
            .OrderByDescending(l => l.CreatedAt)
            .Select(l => new { l.Kind, l.Value })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return new CdpTraitTarget(
            links.FirstOrDefault(l => l.Kind == IdentityKind.BrowserId)?.Value,
            links.FirstOrDefault(l => l.Kind == IdentityKind.CdpGuestRef)?.Value);
    }

    private TimeSpan Backoff(int attempts)
    {
        var sync = options.Value.Sync;
        var factor = Math.Pow(2, Math.Min(attempts, 20));
        var delay = TimeSpan.FromTicks((long)Math.Min(sync.RetryDelay.Ticks * factor, sync.MaxRetryDelay.Ticks));
        return delay > TimeSpan.Zero ? delay : TimeSpan.FromMinutes(1);
    }

    private static List<string> Keys(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object ? [.. document.RootElement.EnumerateObject().Select(p => p.Name)] : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "CDP sync of guest {GuestId} (tenant {TenantId}): {Outcome}, {Traits} traits, {Removed} removed")]
    private static partial void LogSynced(ILogger logger, Guid guestId, Guid tenantId, string outcome, int traits, int removed);

    [LoggerMessage(Level = LogLevel.Warning, Message = "CDP trait sink {Sink} failed for guest {GuestId} (tenant {TenantId}); the sync will be retried")]
    private static partial void LogSinkFailed(ILogger logger, Exception exception, string sink, Guid guestId, Guid tenantId);
}

/// <summary>The behaviour half-lives the projection decays aggregates with (from <c>Ingestion:Aggregates</c>).</summary>
public sealed record CdpTraitSettings(IReadOnlyDictionary<AffinityDimension, TimeSpan> HalfLives);
