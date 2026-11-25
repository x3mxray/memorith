using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Memorith.Core.Recommendations;
using Memorith.Infrastructure.Caching;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Memorith.Infrastructure.Recommendations;

/// <summary>
/// A guest's ranked list for one slot as the session cache stores it (ADR-0011): SKUs with their engine score and
/// explanation key and arguments, no product payloads (the read path loads the current rows on every response
/// anyway). Serialized as JSON by HybridCache; immutable, so L1 may hand out the same instance.
/// </summary>
[ImmutableObject(true)]
public sealed record SessionRecommendationList
{
    /// <summary>Bump when the shape changes; an entry of another version is treated as stale.</summary>
    public const int CurrentVersion = 1;

    public int Version { get; init; } = CurrentVersion;

    public required string Slot { get; init; }

    /// <summary>The profile version the list was computed from (also part of the cache key).</summary>
    public string? ProfileHash { get; init; }

    /// <summary>When the engine computed the list; an entry older than <c>MaxAge</c> is recomputed.</summary>
    public DateTimeOffset ComputedAt { get; init; }

    /// <summary>When the entry was last written (computed or refreshed); drives the sliding TTL.</summary>
    public DateTimeOffset TouchedAt { get; init; }

    /// <summary>Whether the optional rerank (T3.6) ordered the list; the read path then keeps the stored order.</summary>
    public bool Reranked { get; init; }

    /// <summary>Best first.</summary>
    public IReadOnlyList<SessionRecommendationItem> Items { get; init; } = [];
}

/// <summary>One cached item: the SKU, the engine's total score and the template explanation (key + arguments).</summary>
[ImmutableObject(true)]
public sealed record SessionRecommendationItem(string Sku, double Score, string Reason, IReadOnlyDictionary<string, string> ReasonArgs);

/// <summary>How a list was obtained.</summary>
public enum SessionLookupOutcome
{
    /// <summary>A fresh entry was in L1 or L2.</summary>
    Hit,

    /// <summary>No entry: the engine ran and the list was cached.</summary>
    Computed,

    /// <summary>The entry was older than <c>MaxAge</c> (or of an old format): recomputed and cached.</summary>
    Stale,

    /// <summary>The engine ran but a candidate provider failed: the list is used once and not cached.</summary>
    Degraded,
}

/// <summary>Who asks: the read path (inline compute with a time budget, never an LLM) or the warm-up.</summary>
public enum SessionComputeMode
{
    /// <summary>The read path: <see cref="RecommendationSessionOptions.InlineTimeout"/> applies and rerank is off.</summary>
    Inline,

    /// <summary>The warm-up on <c>SessionStarted</c>: no time budget; rerank as the slot settings say (T3.6).</summary>
    WarmUp,
}

/// <summary>The outcome of a <c>RecommendationSessionCache.GetOrComputeAsync</c> lookup.</summary>
/// <param name="List">The list to serve.</param>
/// <param name="Outcome">Whether it came from the cache or was computed.</param>
/// <param name="Result">The engine run, when this lookup computed the list (its products are freshly loaded).</param>
public sealed record SessionLookup(SessionRecommendationList List, SessionLookupOutcome Outcome, RecommendationResult? Result);

/// <summary>
/// The session cache of recommendation lists (architecture §5.2 step 6, §5.3), shared by the read path and the
/// warm-up: one HybridCache entry per guest, slot and profile version, under
/// <c>t:{tenantId}:reco:{guestId:N}:{slot}:{profileHash}</c>. A profile change gives a new key, so the old list is
/// simply never read again and expires.
/// </summary>
/// <remarks>
/// <para><b>Sliding TTL.</b> HybridCache only knows absolute expiry (it writes L2 with
/// <c>AbsoluteExpirationRelativeToNow</c>, so <c>PostgresDistributedCache</c>'s own sliding support is never used).
/// The sliding behaviour is therefore done here, the same way for every L2 (Postgres, Valkey, none): entries are
/// written with <c>Expiration = Ttl</c>, and a hit on an entry whose <see cref="SessionRecommendationList.TouchedAt"/>
/// is older than <c>RefreshAfter</c> writes it again with a fresh <c>Ttl</c>. An entry thus lives between
/// <c>Ttl − RefreshAfter</c> and <c>Ttl</c> after its last use, at the cost of at most one L2 write per entry per
/// <c>RefreshAfter</c> and pod. <c>MaxAge</c> caps how long one computed list is served.</para>
/// <para>Concurrent misses for the same key share one engine run (HybridCache stampede protection). A degraded run
/// (a provider failed) or a timed-out inline run is not cached.</para>
/// </remarks>
public sealed partial class RecommendationSessionCache(
    HybridCache cache,
    IRecommendationEngine engine,
    IRecommendationSettingsProvider settings,
    IOptionsMonitor<RecommendationSessionOptions> options,
    IOptions<CacheOptions> cacheOptions,
    TimeProvider time,
    RecommendationServingTelemetry telemetry,
    ILogger<RecommendationSessionCache> logger)
{
    /// <summary>
    /// The cache key of a guest's list for one slot and profile version, and for a slot with a context relation
    /// (T3c.4) the context item: <c>...:{slot}:{profileHash}</c>, plus <c>:c:{hash of the context id}</c>.
    /// </summary>
    public static string Key(Guid tenantId, Guid guestId, string slot, string? profileHash, string? relatedContext = null)
    {
        var profile = string.IsNullOrEmpty(profileHash) ? "none" : profileHash;
        return string.IsNullOrWhiteSpace(relatedContext)
            ? CacheKeys.ForTenant(tenantId, "reco", guestId.ToString("N"), slot, profile)
            : CacheKeys.ForTenant(tenantId, "reco", guestId.ToString("N"), slot, profile, "c", ContextPart(relatedContext));
    }

    /// <summary>
    /// The guest's list for <paramref name="slot"/> from the cache, or computed by the engine and cached. A hit on
    /// an entry due for it renews the sliding TTL.
    /// </summary>
    /// <exception cref="TimeoutException">An inline run exceeded <see cref="RecommendationSessionOptions.InlineTimeout"/>.</exception>
    public Task<SessionLookup> GetOrComputeAsync(
        Guid tenantId, GuestProfile profile, string slot, SessionComputeMode mode, CancellationToken cancellationToken = default) =>
        GetOrComputeAsync(tenantId, profile, slot, mode, contextSku: null, cancellationToken);

    /// <summary>
    /// As the overload without context, for a request with a context item. The context matters only for a slot with a
    /// <see cref="RecommendationSettings.ContextRelation"/>: its list holds only items related to that context item,
    /// so it is computed with the context and cached under its own key. Any other slot's list does not depend on the
    /// context (the read path blends context neighbours in afterwards), so the context is ignored here.
    /// </summary>
    public async Task<SessionLookup> GetOrComputeAsync(
        Guid tenantId, GuestProfile profile, string slot, SessionComputeMode mode, string? contextSku, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentException.ThrowIfNullOrWhiteSpace(slot);
        using var activity = RecommendationServingTelemetry.ActivitySource.StartActivity(RecommendationServingTelemetry.SessionSpan);
        activity?.SetTag(RecommendationServingTelemetry.TenantTag, tenantId.ToString("D"));
        activity?.SetTag(RecommendationServingTelemetry.SlotTag, slot);
        var caller = mode == SessionComputeMode.Inline ? "read" : "warmup";

        var o = options.CurrentValue;
        var related = !string.IsNullOrWhiteSpace(contextSku) && !string.IsNullOrWhiteSpace(settings.Get(tenantId, slot).ContextRelation)
            ? contextSku.Trim()
            : null;
        var key = Key(tenantId, profile.GuestId, slot, profile.ProfileHash, related);
        var entryOptions = EntryOptions(o);
        var state = new ComputeState(this, tenantId, profile, slot, mode, related);
        SessionRecommendationList list;
        try
        {
            list = await cache.GetOrCreateAsync(
                    key,
                    state,
                    static (s, token) => new ValueTask<SessionRecommendationList>(s.Owner.ComputeForCacheAsync(s, token)),
                    entryOptions,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (DegradedComputeException ex)
        {
            // Also when another caller's run (stampede protection shares one factory call) was the degraded one.
            return Done(activity, caller, new SessionLookup(ex.List, SessionLookupOutcome.Degraded, ex.Result));
        }

        if (state.Result is { } computed)
        {
            return Done(activity, caller, new SessionLookup(list, SessionLookupOutcome.Computed, computed));
        }

        var now = time.GetUtcNow();
        if (list.Version != SessionRecommendationList.CurrentVersion || now - list.ComputedAt >= o.MaxAge)
        {
            var (fresh, result) = await ComputeAsync(state, cancellationToken).ConfigureAwait(false);
            if (result.ProviderFailures.Count > 0)
            {
                return Done(activity, caller, new SessionLookup(fresh, SessionLookupOutcome.Degraded, result));
            }

            await cache.SetAsync(key, fresh, entryOptions, cancellationToken: cancellationToken).ConfigureAwait(false);
            return Done(activity, caller, new SessionLookup(fresh, SessionLookupOutcome.Stale, result));
        }

        if (now - list.TouchedAt >= o.RefreshAfter)
        {
            // The sliding part of the TTL: write the same list again with a fresh expiry. Best effort.
            list = list with { TouchedAt = now };
            try
            {
                await cache.SetAsync(key, list, entryOptions, cancellationToken: cancellationToken).ConfigureAwait(false);
                activity?.SetTag("memorith.recommendations.refreshed", true);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                LogRefreshFailed(logger, ex, key);
            }
        }

        return Done(activity, caller, new SessionLookup(list, SessionLookupOutcome.Hit, null));
    }

    internal HybridCacheEntryOptions EntryOptions(RecommendationSessionOptions o)
    {
        var local = cacheOptions.Value.LocalExpiration;
        return new HybridCacheEntryOptions
        {
            Expiration = o.Ttl,
            LocalCacheExpiration = local < o.Ttl ? local : o.Ttl,
        };
    }

    private SessionLookup Done(Activity? activity, string caller, SessionLookup lookup)
    {
        var result = lookup.Outcome switch
        {
            SessionLookupOutcome.Hit => "hit",
            SessionLookupOutcome.Computed => "miss",
            SessionLookupOutcome.Stale => "stale",
            _ => "degraded",
        };
        telemetry.Lookup(caller, result);
        activity?.SetTag("memorith.recommendations.cache", result);
        activity?.SetTag("memorith.recommendations.items", lookup.List.Items.Count);
        return lookup;
    }

    private async Task<SessionRecommendationList> ComputeForCacheAsync(ComputeState state, CancellationToken cancellationToken)
    {
        var (list, result) = await ComputeAsync(state, cancellationToken).ConfigureAwait(false);
        if (result.ProviderFailures.Count > 0)
        {
            // Thrown out of the HybridCache factory so the partial list is not cached; the caller still serves it.
            throw new DegradedComputeException(list, result);
        }

        state.Result = result;
        return list;
    }

    private async Task<(SessionRecommendationList List, RecommendationResult Result)> ComputeAsync(ComputeState state, CancellationToken cancellationToken)
    {
        var o = options.CurrentValue;
        var slotSettings = settings.Get(state.TenantId, state.Slot);
        var request = new RecommendationRequest
        {
            TenantId = state.TenantId,
            Slot = state.Slot,
            Limit = Math.Min(o.CachedItems, slotSettings.MaxLimit),
            ContextSku = state.RelatedContext,
            Profile = state.Profile,
            Settings = slotSettings,
            // The read path never calls an LLM (CLAUDE.md, ADR-0011): rerank only runs during warm-up (T3.6).
            Rerank = state.Mode == SessionComputeMode.Inline ? false : null,
        };

        RecommendationResult result;
        if (state.Mode == SessionComputeMode.Inline)
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(o.InlineTimeout);
            try
            {
                result = await engine.RecommendAsync(request, budget.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (budget.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"The inline recommendation run exceeded {o.InlineTimeout.TotalMilliseconds:0} ms.");
            }
        }
        else
        {
            result = await engine.RecommendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        if (result.ProviderFailures.Count > 0)
        {
            LogDegraded(logger, state.TenantId, state.Slot, string.Join("; ", result.ProviderFailures.Select(f => $"{f.Provider}: {f.Error}")));
        }

        var now = time.GetUtcNow();
        var list = new SessionRecommendationList
        {
            Slot = state.Slot,
            ProfileHash = state.Profile.ProfileHash,
            ComputedAt = now,
            TouchedAt = now,
            Reranked = result.Rerank.Status == RerankStatus.Applied,
            Items = [.. result.Items.Select(i => new SessionRecommendationItem(
                i.Product.Sku,
                Math.Round(i.Score.Total, 6),
                i.Explanation.TemplateKey,
                new Dictionary<string, string>(i.Explanation.Arguments, StringComparer.Ordinal)))],
        };
        return (list, result);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refreshing the sliding TTL of {Key} failed")]
    private static partial void LogRefreshFailed(ILogger logger, Exception exception, string key);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Degraded recommendation run for tenant {TenantId}, slot {Slot} (not cached): {Failures}")]
    private static partial void LogDegraded(ILogger logger, Guid tenantId, string slot, string failures);

    /// <summary>The context id in a cache key: 16 hex characters of its SHA-256 (ids may hold any character).</summary>
    private static string ContextPart(string context) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(context.Trim().ToLowerInvariant())))[..16];

    private sealed class ComputeState(
        RecommendationSessionCache owner, Guid tenantId, GuestProfile profile, string slot, SessionComputeMode mode, string? relatedContext)
    {
        public RecommendationSessionCache Owner { get; } = owner;

        /// <summary>The context item of a slot with a context relation; null otherwise.</summary>
        public string? RelatedContext { get; } = relatedContext;

        public Guid TenantId { get; } = tenantId;

        public GuestProfile Profile { get; } = profile;

        public string Slot { get; } = slot;

        public SessionComputeMode Mode { get; } = mode;

        /// <summary>Set when this caller's factory ran the engine (and the list was cached).</summary>
        public RecommendationResult? Result { get; set; }
    }

#pragma warning disable CA1064, CA1032 // Private control-flow exception that never leaves this class.
    private sealed class DegradedComputeException(SessionRecommendationList list, RecommendationResult result)
        : Exception("A candidate provider failed; the list is not cached.")
    {
        public SessionRecommendationList List { get; } = list;

        public RecommendationResult Result { get; } = result;
    }
#pragma warning restore CA1064, CA1032
}
