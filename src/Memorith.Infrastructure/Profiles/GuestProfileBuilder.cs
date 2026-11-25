using System.Diagnostics;
using Memorith.Core.Ai;
using Memorith.Core.Behaviour;
using Memorith.Core.Guests;
using Memorith.Core.Memory;
using Memorith.Core.Recommendations;
using Memorith.Core.Signals;
using Memorith.Core.Verticals;
using Memorith.Infrastructure.Ingestion;
using Memorith.Infrastructure.Memory;
using Memorith.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Memorith.Infrastructure.Profiles;

/// <summary>
/// The Recommendation Builder's profile update (architecture §5.1, ADR-0011): reads the guest's active facts,
/// behaviour aggregates and recent orders, composes the profile (<see cref="GuestProfileComposer"/>), embeds the
/// profile text through the <c>Embedding</c> role <b>only when its hash or the embedding model changed</b>, and
/// upserts <c>guest_profile</c>. No recommendation list is built here.
/// </summary>
/// <remarks>
/// Called by <see cref="MemoryChangedProfileUpdate"/> and <see cref="GuestProfileRefreshDueProfileUpdate"/> in the
/// guest's partition, inside the handler's transaction. Idempotent: a second build of the same memory finds the same
/// text and profile hash and writes nothing. When the tenant's AI budget is used up, the old embedding is kept, the
/// filters and affinities are still written (an exclusion must apply at once), and <c>embedding_due_at</c> schedules a
/// retry (<see cref="GuestProfileEmbeddingTimer"/>). A guest that is merged away, erased, or refused consent has its
/// profile removed.
/// </remarks>
public sealed partial class GuestProfileBuilder(
    IOptions<GuestProfileOptions> options,
    ProfileCompositionSettings settings,
    IVerticalPackProvider packs,
    FactEmbedder embedder,
    IAiRoleResolver roles,
    GuestProfileTelemetry telemetry,
    TimeProvider clock,
    ILogger<GuestProfileBuilder> logger)
{
    private const int MaxOrders = 100;

    /// <summary>
    /// Builds and stores the profile of <paramref name="guestId"/> on <paramref name="db"/> (the handler's
    /// transaction); returns the outcome tag. <paramref name="trigger"/> says why the build runs (the
    /// <c>MemoryChanged</c> source, or <c>refresh</c>), for telemetry.
    /// </summary>
    public async Task<string> BuildAsync(Guid tenantId, Guid guestId, string trigger, MemorithDbContext db, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        using var activity = GuestProfileTelemetry.ActivitySource.StartActivity("profile.build");
        activity?.SetTag("memorith.tenant_id", tenantId);
        activity?.SetTag("memorith.guest_id", guestId);
        activity?.SetTag("memorith.profile.trigger", trigger);
        var started = Stopwatch.GetTimestamp();
        try
        {
            var outcome = await BuildCoreAsync(tenantId, guestId, db, activity, cancellationToken).ConfigureAwait(false);
            activity?.SetTag("memorith.profile.outcome", outcome);
            telemetry.Build(outcome, trigger, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            return outcome;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw;
        }
    }

    private async Task<string> BuildCoreAsync(Guid tenantId, Guid guestId, MemorithDbContext db, Activity? activity, CancellationToken ct)
    {
        var existing = await db.GuestProfiles
            .FirstOrDefaultAsync(p => p.TenantId == tenantId && p.GuestId == guestId, ct)
            .ConfigureAwait(false);

        var guest = await db.Guests.AsNoTracking().FirstOrDefaultAsync(g => g.Id == guestId, ct).ConfigureAwait(false);
        if (guest is null || guest.MergedInto is not null || guest.Status != GuestStatus.Active)
        {
            // Merged away (the target gets its own MemoryChanged), erasing or erased: no profile is kept.
            return await RemoveAsync(db, existing, "guest_inactive", ct).ConfigureAwait(false);
        }

        // Privacy (§13): a refused personalization or profiling consent means no profile.
        var refused = await db.Consents.AnyAsync(
            c => c.GuestId == guestId && !c.Granted && (c.Purpose == ConsentPurpose.Personalization || c.Purpose == ConsentPurpose.Profiling),
            ct).ConfigureAwait(false);
        if (refused)
        {
            return await RemoveAsync(db, existing, "no_consent", ct).ConfigureAwait(false);
        }

        var now = clock.GetUtcNow();
        var facts = await db.MemoryFacts.AsNoTracking()
            .Where(f => f.TenantId == tenantId && f.GuestId == guestId && f.Status == FactStatus.Active)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var aggregates = await db.BehaviourAggregates.AsNoTracking()
            .Where(a => a.TenantId == tenantId && a.GuestId == guestId && a.Dimension != AffinityDimension.Product)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var bought = await AlreadyBoughtAsync(db, tenantId, guestId, now, ct).ConfigureAwait(false);

        var composed = GuestProfileComposer.Compose(facts, aggregates, bought, now, settings.WithPack(packs.Get(tenantId)));
        activity?.SetTag("memorith.profile.facts", facts.Count);
        activity?.SetTag("memorith.profile.affinities", composed.TopAffinities.Count);
        if (composed.IsEmpty)
        {
            return await RemoveAsync(db, existing, "empty", ct).ConfigureAwait(false);
        }

        var entry = existing ?? new GuestProfileEntry(tenantId, guestId, now);
        var embedding = await RefreshEmbeddingAsync(entry, composed, tenantId, now, ct).ConfigureAwait(false);
        telemetry.Embedding(embedding);
        activity?.SetTag("memorith.profile.embedding", embedding);

        var profileHash = GuestProfileComposer.ProfileHash(entry.ProfileTextHash, composed.Filters, composed.TopAffinities);
        if (existing is not null && embedding is "reused" or "deferred" && existing.ProfileHash == profileHash)
        {
            // Nothing the engine reads has changed (only the embedding retry may have been cleared or re-armed above).
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return "unchanged";
        }

        entry.SetContent(composed.Filters, composed.TopAffinities, profileHash, now);
        if (existing is null)
        {
            db.GuestProfiles.Add(entry);
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        LogBuilt(logger, guestId, tenantId, embedding, composed.TopAffinities.Count, composed.Filters.Exclusions.Count);
        return "built";
    }

    /// <summary>Embeds the profile text when it (or the model) changed; returns embedded, reused, deferred or cleared.</summary>
    private async Task<string> RefreshEmbeddingAsync(GuestProfileEntry entry, ComposedProfile composed, Guid tenantId, DateTimeOffset now, CancellationToken ct)
    {
        if (composed.Text.Length == 0)
        {
            entry.DeferEmbedding(null);
            if (entry.ProfileEmbedding is null)
            {
                return "reused";
            }

            entry.ClearEmbedding();
            return "cleared";
        }

        var model = roles.Describe(AiRole.Embedding).Model;
        if (entry.ProfileEmbedding is not null && entry.ProfileTextHash == composed.TextHash && entry.EmbeddingModel == model)
        {
            entry.DeferEmbedding(null);
            return "reused";
        }

        try
        {
            var vector = await embedder.EmbedAsync(tenantId, composed.Text, ct).ConfigureAwait(false);
            entry.SetEmbedding(vector, model, composed.TextHash);
            entry.DeferEmbedding(null);
            return "embedded";
        }
        catch (BudgetExceededException ex)
        {
            // Keep the old embedding (or none) and still write the filters; retry the embedding later.
            var retry = options.Value.EmbeddingRetryDelay > TimeSpan.Zero ? options.Value.EmbeddingRetryDelay : TimeSpan.FromMinutes(15);
            entry.DeferEmbedding(now + retry);
            LogBudgetExceeded(logger, entry.GuestId, tenantId, ex.Message);
            return "deferred";
        }
    }

    /// <summary>SKUs on the guest's ORDER signals within the lookback, most recent orders first.</summary>
    private async Task<List<string>> AlreadyBoughtAsync(MemorithDbContext db, Guid tenantId, Guid guestId, DateTimeOffset now, CancellationToken ct)
    {
        var since = now - options.Value.AlreadyBoughtLookback;
        var payloads = await db.Signals.AsNoTracking()
            .Where(s => s.TenantId == tenantId && s.GuestId == guestId && s.Kind == SignalKind.Order && s.OccurredAt >= since)
            .OrderByDescending(s => s.OccurredAt)
            .Take(MaxOrders)
            .Select(s => s.Payload)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var skus = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var payload in payloads)
        {
            SignalPayload parsed;
            try
            {
                parsed = SignalPayload.Parse(payload);
            }
            catch (System.Text.Json.JsonException)
            {
                continue;
            }

            foreach (var product in parsed.Products)
            {
                if (seen.Add(product.Sku) && skus.Count < options.Value.MaxAlreadyBought)
                {
                    skus.Add(product.Sku);
                }
            }
        }

        return skus;
    }

    private static async Task<string> RemoveAsync(MemorithDbContext db, GuestProfileEntry? existing, string outcome, CancellationToken ct)
    {
        if (existing is null)
        {
            return outcome;
        }

        db.GuestProfiles.Remove(existing);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return outcome == "empty" ? "removed" : outcome;
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Built the profile of guest {GuestId} (tenant {TenantId}): embedding {Embedding}, {Affinities} affinities, {Exclusions} exclusions")]
    private static partial void LogBuilt(ILogger logger, Guid guestId, Guid tenantId, string embedding, int affinities, int exclusions);

    [LoggerMessage(Level = LogLevel.Warning, Message = "AI budget used up while embedding the profile of guest {GuestId} (tenant {TenantId}); kept the old embedding and scheduled a retry: {Reason}")]
    private static partial void LogBudgetExceeded(ILogger logger, Guid guestId, Guid tenantId, string reason);
}
