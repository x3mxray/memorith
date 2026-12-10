using System.Diagnostics;
using Memorith.Core.Guests;
using Memorith.Core.Messages;
using Memorith.Core.Tenancy;
using Memorith.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Memorith.Infrastructure.Erasure;

/// <summary>What <see cref="GuestErasureRequests.RequestAsync"/> did.</summary>
public enum ErasureRequestOutcome
{
    /// <summary>A new request: the guest is now erasing and <c>GuestErased</c> is in the outbox.</summary>
    Requested,

    /// <summary>The guest was already being erased; the pending request is returned.</summary>
    AlreadyPending,

    /// <summary>The guest was already erased; its completed request is returned.</summary>
    AlreadyErased,

    /// <summary>No such guest in the tenant.</summary>
    NotFound,
}

public sealed record ErasureRequestResult(ErasureRequestOutcome Outcome, ErasureRequest? Request);

/// <summary>
/// Starts a GDPR erasure (architecture §13, diagram 18; T5.1), for the Memory API and Memorith Admin. In one transaction it
/// locks the guest row (the lock every fact writer takes), follows a merge to the guest that holds the data, marks the
/// guest <see cref="GuestStatus.Erasing"/> (intake, the fact writers, the read path and every worker then leave it
/// alone), adds an <see cref="ErasureRequest"/> and publishes <see cref="GuestErased"/> through the outbox. The Workers do
/// the erasing (<see cref="GuestEraser"/>). Asking again while it runs, or after it finished, returns the same request.
/// </summary>
/// <remarks>
/// Runs inside the connection's execution strategy with a fresh DI scope per attempt, like the fact writer.
/// </remarks>
public sealed class GuestErasureRequests(
    IServiceScopeFactory scopeFactory,
    MemorithDbContext db,
    IOptions<ErasureOptions> options,
    ErasureTelemetry telemetry,
    TimeProvider clock)
{
    /// <summary>Most merge hops followed from the requested guest to the guest that holds the data.</summary>
    private const int MaxMergeHops = 10;

    /// <param name="tenantId">The caller's tenant.</param>
    /// <param name="guestId">The guest to erase (a merged guest is followed to its merge target).</param>
    /// <param name="requestedBy">Who asks: <c>api/{client}</c> or <c>admin/{staff user}</c> (no PII of the guest).</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    public async Task<ErasureRequestResult> RequestAsync(Guid tenantId, Guid guestId, string requestedBy, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestedBy);
        using var activity = ErasureTelemetry.ActivitySource.StartActivity("erasure.request");
        activity?.SetTag("memorith.tenant_id", tenantId);
        activity?.SetTag("memorith.guest_id", guestId);

        var strategy = db.Database.CreateExecutionStrategy();
        var result = await strategy.ExecuteAsync(
            (Requests: this, TenantId: tenantId, GuestId: guestId, RequestedBy: requestedBy),
            static (_, s, ct) => s.Requests.AttemptAsync(s.TenantId, s.GuestId, s.RequestedBy, ct),
            verifySucceeded: null,
            cancellationToken).ConfigureAwait(false);

        var outcome = result.Outcome switch
        {
            ErasureRequestOutcome.Requested => "requested",
            ErasureRequestOutcome.AlreadyPending => "already_pending",
            ErasureRequestOutcome.AlreadyErased => "already_erased",
            _ => "not_found",
        };
        activity?.SetTag("memorith.erasure.outcome", outcome);
        activity?.SetTag("memorith.erasure.id", result.Request?.Id);
        telemetry.Request(outcome);
        return result;
    }

    private async Task<ErasureRequestResult> AttemptAsync(Guid tenantId, Guid guestId, string requestedBy, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().SetTenant(tenantId);
        var attemptDb = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        await attemptDb.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

        var guest = await LockAsync(attemptDb, tenantId, guestId, ct).ConfigureAwait(false);
        for (var hops = 0; guest?.MergedInto is { } target && hops < MaxMergeHops; hops++)
        {
            guest = await LockAsync(attemptDb, tenantId, target, ct).ConfigureAwait(false);
        }

        if (guest is null || guest.MergedInto is not null)
        {
            return new ErasureRequestResult(ErasureRequestOutcome.NotFound, null);
        }

        if (guest.Status != GuestStatus.Active)
        {
            var existing = await attemptDb.ErasureRequests.AsNoTracking()
                .Where(r => r.GuestId == guest.Id)
                .OrderBy(r => r.Status == ErasureStatus.Pending ? 0 : 1)
                .ThenByDescending(r => r.RequestedAt)
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
            return existing is null
                ? new ErasureRequestResult(ErasureRequestOutcome.NotFound, null)
                : new ErasureRequestResult(
                    guest.Status == GuestStatus.Erasing ? ErasureRequestOutcome.AlreadyPending : ErasureRequestOutcome.AlreadyErased, existing);
        }

        var now = clock.GetUtcNow();
        guest.BeginErasure();
        var request = new ErasureRequest(Guid.CreateVersion7(now), tenantId, guest.Id, requestedBy, now, now + options.Value.RedeliverAfter);
        attemptDb.ErasureRequests.Add(request);
        await attemptDb.SaveChangesAsync(ct).ConfigureAwait(false);
        await scope.ServiceProvider.GetRequiredService<IMessagePublisher>()
            .PublishAsync(new GuestErased(tenantId, guest.Id, request.Id, now)).ConfigureAwait(false);
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(ct).ConfigureAwait(false);
        Activity.Current?.SetTag("memorith.erased_guest_id", guest.Id);
        return new ErasureRequestResult(ErasureRequestOutcome.Requested, request);
    }

    /// <summary>The guest row, locked (<c>FOR UPDATE</c>, like the write cycle's guest lock) and tracked.</summary>
    private static async Task<Guest?> LockAsync(MemorithDbContext db, Guid tenantId, Guid guestId, CancellationToken ct) =>
        (await db.Guests
            .FromSql($"SELECT * FROM guest WHERE id = {guestId} AND tenant_id = {tenantId} FOR UPDATE")
            .IgnoreQueryFilters([MemorithDbContext.TenantFilter])
            .AsTracking()
            .ToListAsync(ct)
            .ConfigureAwait(false))
        .SingleOrDefault();
}
