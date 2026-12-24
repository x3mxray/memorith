using System.Text.Json;
using Memorith.Core.Guests;
using Memorith.Core.Messages;
using Memorith.Infrastructure.Caching;
using Memorith.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Memorith.Infrastructure.Erasure;

/// <summary>
/// The Workers' half of a GDPR erasure (architecture §13, diagram 18; T5.1), run by the <see cref="GuestErased"/> handler in
/// the guest's partition and inside its transaction:
/// <list type="number">
/// <item>CDP first (<see cref="IErasureCdpClearer"/>, the CdpSync role), while the browser ids and the synced keys still exist.
/// A failure keeps the guest erasing and the data in place, and the erasure timer publishes <c>GuestErased</c> again
/// with backoff; after <c>Erasure:Cdp:MaxAttempts</c> the data is erased anyway and CDP is recorded as failed.</item>
/// <item>Then every row of the guest and of the guests merged into it: facts with their embeddings and audit rows,
/// signals and their dedupe keys, behaviour aggregates, session state, extraction batches, the profile and its embedding,
/// the CDP sync state, the segment memberships (Insights), consents, identity links, and the session cache entries in the
/// Postgres L2.</item>
/// <item>The tombstone: the guest rows stay, in status <see cref="GuestStatus.Erased"/> (ids and times only), and the
/// <see cref="ErasureRequest"/> is completed with row counts and the CDP outcome. <c>admin_access_log</c> rows stay too:
/// they hold no PII and are append-only.</item>
/// </list>
/// </summary>
/// <remarks>
/// Every other handler skips a guest that is not active, so messages still queued for the guest do nothing. Session cache
/// entries in Valkey or in a process's L1 are not deleted (their keys hold a profile hash nobody can compute any more);
/// they are unreachable, because no reference resolves to the erased guest, and expire with their TTL.
/// </remarks>
public sealed partial class GuestEraser(
    IEnumerable<IErasureCdpClearer> cdpClearers,
    IOptions<ErasureOptions> options,
    ErasureTelemetry telemetry,
    TimeProvider clock,
    ILogger<GuestEraser> logger)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    private readonly IErasureCdpClearer? _cdp = cdpClearers.LastOrDefault();

    /// <summary>Erases the guest of <paramref name="message"/> on <paramref name="db"/> (the handler's transaction); returns the outcome tag.</summary>
    public async Task<string> EraseAsync(GuestErased message, MemorithDbContext db, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(db);
        using var activity = ErasureTelemetry.ActivitySource.StartActivity("erasure.run");
        activity?.SetTag("memorith.tenant_id", message.TenantId);
        activity?.SetTag("memorith.guest_id", message.GuestId);
        activity?.SetTag("memorith.erasure.id", message.ErasureRequestId);

        var (outcome, cdp) = await EraseCoreAsync(message, db, cancellationToken).ConfigureAwait(false);
        activity?.SetTag("memorith.erasure.outcome", outcome);
        activity?.SetTag("memorith.erasure.cdp", cdp);
        telemetry.Run(outcome, cdp);
        return outcome;
    }

    private async Task<(string Outcome, string? Cdp)> EraseCoreAsync(GuestErased message, MemorithDbContext db, CancellationToken ct)
    {
        var tenantId = message.TenantId;
        var request = await db.ErasureRequests.FirstOrDefaultAsync(r => r.Id == message.ErasureRequestId && r.TenantId == tenantId, ct).ConfigureAwait(false);
        if (request is null || request.GuestId != message.GuestId)
        {
            return ("not_found", null);
        }

        if (request.Status == ErasureStatus.Completed)
        {
            return ("already_completed", Tag(request.Cdp));
        }

        var family = await FamilyAsync(db, tenantId, request.GuestId, ct).ConfigureAwait(false);
        var guests = await db.Guests.Where(g => g.TenantId == tenantId && family.Contains(g.Id)).ToListAsync(ct).ConfigureAwait(false);
        var now = clock.GetUtcNow();

        // 1. CDP, while the targets and the synced keys are still there.
        var cdp = await ClearCdpAsync(db, tenantId, request, guests, ct).ConfigureAwait(false);
        if (cdp.Error is not null)
        {
            var settings = options.Value.Cdp;
            if (request.Attempts + 1 < settings.MaxAttempts)
            {
                request.CdpFailed(cdp.Error, now + Backoff(request.Attempts, settings));
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                LogCdpRetry(logger, request.Id, tenantId, request.Attempts, cdp.Error);
                return ("cdp_retry", null);
            }

            LogCdpGaveUp(logger, request.Id, tenantId, request.Attempts + 1, cdp.Error);
            request.CdpFailed(cdp.Error, now);
            cdp = new ErasureCdpResult(ErasureCdpOutcome.Failed, cdp.Error);
        }

        // 2. Every row of the guests (one transaction with the request's completion).
        var deleted = await DeleteAsync(db, tenantId, family, ct).ConfigureAwait(false);

        // 3. The tombstone.
        foreach (var guest in guests)
        {
            if (guest.Status == GuestStatus.Active)
            {
                guest.BeginErasure();
            }

            if (guest.Status == GuestStatus.Erasing)
            {
                guest.CompleteErasure();
            }
        }

        request.Complete(cdp.Outcome, JsonSerializer.Serialize(deleted, Json), now);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        LogErased(logger, request.Id, tenantId, family.Count, deleted.Values.Sum(), Tag(cdp.Outcome));
        return ("completed", Tag(cdp.Outcome));
    }

    private async Task<ErasureCdpResult> ClearCdpAsync(
        MemorithDbContext db, Guid tenantId, ErasureRequest request, List<Guest> guests, CancellationToken ct)
    {
        if (guests.Count > 0 && guests.All(g => g.IsSynthetic))
        {
            return new ErasureCdpResult(ErasureCdpOutcome.Synthetic);
        }

        if (_cdp is null)
        {
            // Nothing could have been synced if no state exists; otherwise this pod can't reach CDP (role off here).
            var ids = guests.Select(g => g.Id).ToList();
            var synced = await db.CdpSyncStates.AnyAsync(s => s.TenantId == tenantId && ids.Contains(s.GuestId) && s.TraitsHash != null, ct)
                .ConfigureAwait(false);
            return new ErasureCdpResult(synced ? ErasureCdpOutcome.NotConfigured : ErasureCdpOutcome.NothingSynced);
        }

        return await _cdp.ClearAsync(tenantId, request.GuestId, [.. guests.Select(g => g.Id)], db, ct).ConfigureAwait(false);
    }

    /// <summary>The guest and, recursively, every guest merged into it (their data moved to it, their rows stayed).</summary>
    private static async Task<List<Guid>> FamilyAsync(MemorithDbContext db, Guid tenantId, Guid guestId, CancellationToken ct) =>
        await db.Database.SqlQuery<Guid>($"""
            WITH RECURSIVE family(id) AS (
                SELECT id FROM guest WHERE tenant_id = {tenantId} AND id = {guestId}
                UNION
                SELECT g.id FROM guest g JOIN family f ON g.merged_into = f.id WHERE g.tenant_id = {tenantId}
            )
            SELECT id AS "Value" FROM family
            """).ToListAsync(ct).ConfigureAwait(false);

    /// <summary>Deletes every row of <paramref name="guestIds"/>; returns the counts by table (no values).</summary>
    private static async Task<SortedDictionary<string, int>> DeleteAsync(MemorithDbContext db, Guid tenantId, List<Guid> guestIds, CancellationToken ct)
    {
        var deleted = new SortedDictionary<string, int>(StringComparer.Ordinal);

        // Audit rows first (they hold fact snapshots), then the facts with their embeddings.
        deleted["fact_audit"] = await db.FactAudits.Where(a => a.TenantId == tenantId && guestIds.Contains(a.GuestId)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        deleted["memory_fact"] = await db.MemoryFacts.Where(f => f.TenantId == tenantId && guestIds.Contains(f.GuestId)).ExecuteDeleteAsync(ct).ConfigureAwait(false);

        // The dedupe keys have no guest id: they go by the guest's signal ids, before the signals.
        var signals = db.Signals.Where(s => s.TenantId == tenantId && guestIds.Contains(s.GuestId)).Select(s => s.Id);
        deleted["signal_dedupe"] = await db.SignalDedupe.Where(d => d.TenantId == tenantId && signals.Contains(d.SignalId)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        deleted["signal"] = await db.Signals.Where(s => s.TenantId == tenantId && guestIds.Contains(s.GuestId)).ExecuteDeleteAsync(ct).ConfigureAwait(false);

        deleted["behaviour_aggregate"] = await db.BehaviourAggregates.Where(a => a.TenantId == tenantId && guestIds.Contains(a.GuestId)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        deleted["guest_activity"] = await db.GuestActivities.Where(a => a.TenantId == tenantId && guestIds.Contains(a.GuestId)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        deleted["extraction_batch"] = await db.ExtractionBatches.Where(b => b.TenantId == tenantId && guestIds.Contains(b.GuestId)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        deleted["guest_profile"] = await db.GuestProfiles.Where(p => p.TenantId == tenantId && guestIds.Contains(p.GuestId)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        deleted["cdp_sync_state"] = await db.CdpSyncStates.Where(s => s.TenantId == tenantId && guestIds.Contains(s.GuestId)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        deleted["trait_membership"] = await db.TraitMemberships.Where(m => m.TenantId == tenantId && guestIds.Contains(m.GuestId)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        deleted["consent"] = await db.Consents.Where(c => c.TenantId == tenantId && guestIds.Contains(c.GuestId)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        deleted["identity_link"] = await db.IdentityLinks.Where(l => l.TenantId == tenantId && guestIds.Contains(l.GuestId)).ExecuteDeleteAsync(ct).ConfigureAwait(false);

        // The session cache (Postgres L2): keys t:{tenant}:reco:{guestId:N}:... (CacheKeys, RecommendationSessionCache).
        var cacheEntries = 0;
        foreach (var guestId in guestIds)
        {
            var prefix = EscapeLike(CacheKeys.ForTenant(tenantId, "reco", guestId.ToString("N"))) + ":%";
            cacheEntries += await db.Database.ExecuteSqlAsync($"DELETE FROM cache_entry WHERE key LIKE {prefix}", ct).ConfigureAwait(false);
        }

        deleted["cache_entry"] = cacheEntries;
        return deleted;
    }

    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);

    private static TimeSpan Backoff(int attempts, ErasureCdpOptions settings)
    {
        var factor = Math.Pow(2, Math.Min(attempts, 20));
        return TimeSpan.FromTicks((long)Math.Min(settings.RetryDelay.Ticks * factor, settings.MaxRetryDelay.Ticks));
    }

    private static string Tag(ErasureCdpOutcome outcome) => JsonNamingPolicy.SnakeCaseLower.ConvertName(outcome.ToString());

    [LoggerMessage(Level = LogLevel.Information, Message = "Erasure {ErasureId} (tenant {TenantId}) completed: {Guests} guest rows tombstoned, {Rows} rows deleted, CDP {Cdp}")]
    private static partial void LogErased(ILogger logger, Guid erasureId, Guid tenantId, int guests, int rows, string cdp);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Erasure {ErasureId} (tenant {TenantId}): clearing CDP failed (attempt {Attempts}, {Error}); retrying later, the guest's data is kept until then")]
    private static partial void LogCdpRetry(ILogger logger, Guid erasureId, Guid tenantId, int attempts, string error);

    [LoggerMessage(Level = LogLevel.Error, Message = "Erasure {ErasureId} (tenant {TenantId}): clearing CDP failed {Attempts} times ({Error}); erasing Memorith's data anyway. CDP needs an operator")]
    private static partial void LogCdpGaveUp(ILogger logger, Guid erasureId, Guid tenantId, int attempts, string error);
}
