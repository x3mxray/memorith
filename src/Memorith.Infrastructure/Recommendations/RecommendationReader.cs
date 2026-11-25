using System.Diagnostics;
using Memorith.Core.Guests;
using Memorith.Core.Intake;
using Memorith.Core.RecommendationData;
using Memorith.Core.Recommendations;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Memorith.Infrastructure.Recommendations;

/// <summary>One read request (already validated by the endpoint).</summary>
/// <param name="TenantId">The caller's tenant (from the API key).</param>
/// <param name="GuestRefKind">What <paramref name="GuestRef"/> is.</param>
/// <param name="GuestRef">The external guest reference; an unknown one is never created.</param>
/// <param name="Slot">The normalized slot name.</param>
/// <param name="Limit">Items to return, 1..the slot's <c>MaxLimit</c>.</param>
/// <param name="ContextSku">The product the guest is looking at (PDP) or the last cart item; blended in, never returned.</param>
public sealed record RecommendationReadRequest(
    Guid TenantId,
    IdentityKind GuestRefKind,
    string GuestRef,
    string Slot,
    int Limit,
    string? ContextSku);

/// <summary>Where a response's list came from.</summary>
public enum RecommendationSource
{
    /// <summary>The guest's list from the session cache (L1 or L2).</summary>
    Cache,

    /// <summary>The guest's list computed inline on a cache miss (and cached).</summary>
    Computed,

    /// <summary>The tenant's popular items (no profile, unknown guest, or degraded mode).</summary>
    Popular,
}

/// <summary>An explanation as served: template key and arguments (for localization) plus the rendered text.</summary>
public sealed record ServedExplanation(string Key, IReadOnlyDictionary<string, string> Args, string Text);

/// <summary>One served item: the current product row (price, stock as of now) with its score and explanation.</summary>
public sealed record ServedRecommendation(int Rank, ProductSnapshot Product, double Score, ServedExplanation Explanation);

/// <summary>The read path's answer. <see cref="Items"/> is null when nothing could be served (the database is down and no popular list is cached).</summary>
public sealed record RecommendationReadResult(
    string Slot,
    RecommendationSource Source,
    bool Degraded,
    IReadOnlyList<ServedRecommendation>? Items,
    int FilteredOut);

/// <summary>
/// The read path (architecture §5.3): <c>GET /v1/recommendations/{guestRef}</c>. Scoped (request scope).
/// <list type="number">
/// <item>Find the guest (never creates one) and its profile.</item>
/// <item>With a profile: the session cache (L1, L2), or an inline engine run on a miss, written to the cache
/// (<see cref="RecommendationSessionCache"/>, no LLM). Without one (unknown or new guest): the tenant's popular items
/// in the context product's category, else global (<see cref="PopularLists"/>).</item>
/// <item>Live re-check on every response: the current product rows are loaded and every hard filter runs again
/// (inactive, removed, out of stock, hidden, budget on today's price, exclusions, already bought, the context
/// product itself); what fails is dropped.</item>
/// <item>Context blend: co-purchase neighbours of the context product add <c>ContextWeight × weight</c> to their score
/// (new items enter with that score), explained as "Often bought together with …".</item>
/// </list>
/// Degraded mode: a failing guest/profile read or engine run (or an inline run over its time budget) falls back to
/// popular items; a failing product read serves the cached popular list's captured copy; with neither,
/// <see cref="RecommendationReadResult.Items"/> is null (503).
/// </summary>
public sealed partial class RecommendationReader(
    IGuestFinder guests,
    IGuestProfileStore profiles,
    RecommendationSessionCache sessions,
    PopularLists popular,
    ICoPurchaseStore coPurchase,
    IProductSnapshotLoader loader,
    RelatedItemsQuery related,
    IRecommendationSettingsProvider settingsProvider,
    IOptionsMonitor<RecommendationSessionOptions> options,
    RecommendationServingTelemetry telemetry,
    ILogger<RecommendationReader> logger)
{
    private const int MaxContextCategories = 3;

    public async Task<RecommendationReadResult> ReadAsync(RecommendationReadRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var started = Stopwatch.GetTimestamp();
        using var activity = RecommendationServingTelemetry.ActivitySource.StartActivity(RecommendationServingTelemetry.ReadSpan);
        activity?.SetTag(RecommendationServingTelemetry.TenantTag, request.TenantId.ToString("D"));
        activity?.SetTag(RecommendationServingTelemetry.SlotTag, request.Slot);

        var result = await ReadCoreAsync(request, cancellationToken).ConfigureAwait(false);

        var source = result.Items is null ? "unavailable" : result.Source.ToString().ToLowerInvariant();
        activity?.SetTag(RecommendationServingTelemetry.SourceTag, source);
        activity?.SetTag("memorith.recommendations.degraded", result.Degraded);
        activity?.SetTag("memorith.recommendations.items", result.Items?.Count ?? 0);
        activity?.SetTag("memorith.recommendations.filtered_out", result.FilteredOut);
        telemetry.Request(source, result.Degraded, Stopwatch.GetElapsedTime(started));
        return result;
    }

    private async Task<RecommendationReadResult> ReadCoreAsync(RecommendationReadRequest request, CancellationToken cancellationToken)
    {
        var tenantId = request.TenantId;
        var settings = settingsProvider.Get(tenantId, request.Slot);
        var context = string.IsNullOrWhiteSpace(request.ContextSku) ? null : request.ContextSku.Trim();
        var degraded = false;

        // 1. Guest and profile (one indexed lookup each). Failure → treat as a guest without a profile.
        GuestProfile? profile = null;
        try
        {
            var guest = await guests.FindAsync(tenantId, request.GuestRefKind, request.GuestRef, cancellationToken).ConfigureAwait(false);
            if (guest is { Status: GuestStatus.Active } active)
            {
                profile = await profiles.GetAsync(tenantId, active.GuestId, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (IsFailure(ex, cancellationToken))
        {
            degraded = true;
            LogDegraded(logger, ex, "guest/profile lookup", tenantId);
        }

        // Products already read in this request, by SKU (an inline run's snapshots are current).
        var known = new Dictionary<string, ProductSnapshot>(StringComparer.Ordinal);

        // 2. The base list: the guest's (cache or inline) or popular.
        IReadOnlyList<BaseItem>? baseItems = null;
        var source = RecommendationSource.Popular;
        var keepOrder = false;
        if (profile is not null)
        {
            try
            {
                var lookup = await sessions.GetOrComputeAsync(tenantId, profile, request.Slot, SessionComputeMode.Inline, context, cancellationToken)
                    .ConfigureAwait(false);
                source = lookup.Outcome == SessionLookupOutcome.Hit ? RecommendationSource.Cache : RecommendationSource.Computed;
                degraded |= lookup.Outcome == SessionLookupOutcome.Degraded;
                keepOrder = lookup.List.Reranked;
                baseItems = [.. lookup.List.Items.Select(i => new BaseItem(i.Sku, i.Score, i.Reason, i.ReasonArgs))];
                foreach (var item in lookup.Result?.Items ?? [])
                {
                    known[item.Product.Sku] = item.Product;
                }
            }
            catch (Exception ex) when (IsFailure(ex, cancellationToken))
            {
                degraded = true;
                LogDegraded(logger, ex, "inline recommendation run", tenantId);
            }
        }

        if (baseItems is null)
        {
            // The context product's categories pick the popular scope.
            if (context is not null && !known.ContainsKey(context))
            {
                try
                {
                    foreach (var (sku, product) in await loader.LoadAsync(tenantId, [context], cancellationToken).ConfigureAwait(false))
                    {
                        known[sku] = product;
                    }
                }
                catch (Exception ex) when (IsFailure(ex, cancellationToken))
                {
                    degraded = true;
                    LogDegraded(logger, ex, "context product", tenantId);
                }
            }

            try
            {
                var popularList = await PopularForAsync(tenantId, context is not null && known.TryGetValue(context, out var c) ? c : null, cancellationToken)
                    .ConfigureAwait(false);
                baseItems = [.. popularList.Items.Select(i => new BaseItem(i.Sku, i.Score, ExplanationTemplates.Popular, NoArgs))];
            }
            catch (Exception ex) when (IsFailure(ex, cancellationToken))
            {
                LogDegraded(logger, ex, "popular items", tenantId);
                return new RecommendationReadResult(request.Slot, RecommendationSource.Popular, Degraded: true, Items: null, FilteredOut: 0);
            }

            // A slot with a context relation (a destination's hotels, T3c.4): popular items rarely cover the context
            // item's related items, so they are added after the popular ones.
            if (settings.ContextRelation is { Length: > 0 } relation && context is not null)
            {
                try
                {
                    var rows = await related.FindAsync(
                            tenantId, relation, context, ScopedCandidateProvider.KindsOf(settings), settings.Candidates.Related, profile: null, cancellationToken)
                        .ConfigureAwait(false);
                    var listed = baseItems.Select(b => b.Sku).ToHashSet(StringComparer.Ordinal);
                    baseItems = [.. baseItems, .. rows.Where(r => listed.Add(r.Sku)).Select(r => new BaseItem(r.Sku, 0, ExplanationTemplates.Default, NoArgs))];
                }
                catch (Exception ex) when (IsFailure(ex, cancellationToken))
                {
                    degraded = true;
                    LogDegraded(logger, ex, "related items", tenantId);
                }
            }
        }

        // 3. Co-purchase neighbours of the context product (precomputed rows; one indexed range scan).
        IReadOnlyList<CoPurchaseNeighbour> neighbours = [];
        var o = options.CurrentValue;
        if (context is not null && o.ContextNeighbours > 0 && o.ContextWeight > 0)
        {
            try
            {
                neighbours = await coPurchase.GetNeighboursAsync(tenantId, context, o.ContextNeighbours, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsFailure(ex, cancellationToken))
            {
                degraded = true;
                LogDegraded(logger, ex, "context neighbours", tenantId);
            }
        }

        // 4. The live re-check: the current rows of everything that may be served, in one query.
        var missing = baseItems.Select(i => i.Sku).Concat(neighbours.Select(n => n.Sku)).Append(context)
            .Where(s => s is not null && !known.ContainsKey(s))
            .Select(s => s!)
            .ToList();
        if (missing.Count > 0)
        {
            try
            {
                foreach (var (sku, product) in await loader.LoadAsync(tenantId, missing, cancellationToken).ConfigureAwait(false))
                {
                    known[sku] = product;
                }
            }
            catch (Exception ex) when (IsFailure(ex, cancellationToken))
            {
                // Without current rows nothing can be re-checked: serve the popular list's captured copy, if cached.
                LogDegraded(logger, ex, "product re-check", tenantId);
                return await CapturedPopularAsync(request, settings, context, known, cancellationToken).ConfigureAwait(false);
            }
        }

        var (items, filteredOut) = Assemble(request, settings, profile, context, baseItems, neighbours, known, keepOrder);
        return new RecommendationReadResult(request.Slot, source, degraded, items, filteredOut);
    }

    /// <summary>Popular items in the context product's category (first category that has a list), else global.</summary>
    private async Task<PopularList> PopularForAsync(Guid tenantId, ProductSnapshot? contextProduct, CancellationToken cancellationToken)
    {
        foreach (var category in contextProduct?.Categories.Where(c => !string.IsNullOrWhiteSpace(c)).Take(MaxContextCategories) ?? [])
        {
            var list = await popular.GetAsync(tenantId, PopularScope.ForCategory(category), cancellationToken).ConfigureAwait(false);
            if (list.Items.Count > 0)
            {
                return list;
            }
        }

        return await popular.GetAsync(tenantId, PopularScope.Global, cancellationToken).ConfigureAwait(false);
    }

    private async Task<RecommendationReadResult> CapturedPopularAsync(
        RecommendationReadRequest request, RecommendationSettings settings, string? context, Dictionary<string, ProductSnapshot> known, CancellationToken cancellationToken)
    {
        PopularList list;
        try
        {
            list = await PopularForAsync(request.TenantId, context is not null && known.TryGetValue(context, out var c) ? c : null, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (IsFailure(ex, cancellationToken))
        {
            LogDegraded(logger, ex, "cached popular items", request.TenantId);
            return new RecommendationReadResult(request.Slot, RecommendationSource.Popular, Degraded: true, Items: null, FilteredOut: 0);
        }

        var captured = new Dictionary<string, ProductSnapshot>(StringComparer.Ordinal);
        foreach (var item in list.Items)
        {
            captured[item.Sku] = item.ToSnapshot(request.TenantId);
        }

        var baseItems = list.Items.Select(i => new BaseItem(i.Sku, i.Score, ExplanationTemplates.Popular, NoArgs)).ToList();
        var (items, filteredOut) = Assemble(request, settings, profile: null, context, baseItems, [], captured, keepOrder: false);
        return new RecommendationReadResult(request.Slot, RecommendationSource.Popular, Degraded: true, items, filteredOut);
    }

    private (IReadOnlyList<ServedRecommendation> Items, int FilteredOut) Assemble(
        RecommendationReadRequest request,
        RecommendationSettings settings,
        GuestProfile? profile,
        string? context,
        IReadOnlyList<BaseItem> baseItems,
        IReadOnlyList<CoPurchaseNeighbour> neighbours,
        IReadOnlyDictionary<string, ProductSnapshot> products,
        bool keepOrder)
    {
        var filterContext = new FilterContext(request.TenantId, profile, context, settings);
        var dropped = new Dictionary<string, int>(StringComparer.Ordinal);
        var blended = new List<Blended>(baseItems.Count + neighbours.Count);
        var index = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var item in baseItems)
        {
            if (index.ContainsKey(item.Sku))
            {
                continue;
            }

            if (Eligible(item.Sku, products, filterContext, dropped) is { } product)
            {
                index[item.Sku] = blended.Count;
                blended.Add(new Blended(product, item.Score, item.Reason, item.Args));
            }
        }

        var weight = options.CurrentValue.ContextWeight;
        if (neighbours.Count > 0 && context is not null)
        {
            var anchor = products.TryGetValue(context, out var contextProduct) ? contextProduct.DisplayName : context;
            var args = new Dictionary<string, string>(StringComparer.Ordinal) { ["product"] = anchor };
            foreach (var neighbour in neighbours)
            {
                var add = weight * neighbour.Weight;
                if (index.TryGetValue(neighbour.Sku, out var at))
                {
                    var existing = blended[at];
                    blended[at] = add > existing.Score
                        ? existing with { Score = existing.Score + add, Reason = ExplanationTemplates.BoughtTogether, Args = args }
                        : existing with { Score = existing.Score + add };
                }
                else if (Eligible(neighbour.Sku, products, filterContext, dropped) is { } product)
                {
                    index[neighbour.Sku] = blended.Count;
                    blended.Add(new Blended(product, add, ExplanationTemplates.BoughtTogether, args));
                }
            }

            // Blending changes scores, so order by score again (a reranked list keeps its order without context).
            keepOrder = false;
        }

        IEnumerable<Blended> ordered = keepOrder
            ? blended
            : blended.OrderByDescending(b => b.Score).ThenBy(b => b.Product.Sku, StringComparer.Ordinal);

        var served = new List<ServedRecommendation>(Math.Min(request.Limit, blended.Count));
        foreach (var item in ordered.Take(request.Limit))
        {
            var text = ExplanationTemplates.Render(item.Reason, item.Args, settings.ExplanationTemplates);
            served.Add(new ServedRecommendation(served.Count + 1, item.Product, Math.Round(item.Score, 4), new ServedExplanation(item.Reason, item.Args, text)));
        }

        foreach (var (reason, count) in dropped)
        {
            telemetry.Filtered(reason, count);
        }

        return (served, dropped.Values.Sum());
    }

    private static ProductSnapshot? Eligible(
        string sku, IReadOnlyDictionary<string, ProductSnapshot> products, FilterContext filterContext, Dictionary<string, int> dropped)
    {
        if (!products.TryGetValue(sku, out var product))
        {
            Count(dropped, "missing");
            return null;
        }

        if (HardFilters.Check(product, filterContext) is { } reason)
        {
            Count(dropped, reason.Code.ToString());
            return null;
        }

        return product;
    }

    private static void Count(Dictionary<string, int> dropped, string reason) =>
        dropped[reason] = dropped.TryGetValue(reason, out var n) ? n + 1 : 1;

    /// <summary>Any failure except the caller going away (request aborted).</summary>
    private static bool IsFailure(Exception ex, CancellationToken cancellationToken) =>
        ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested;

    private static readonly IReadOnlyDictionary<string, string> NoArgs = new Dictionary<string, string>(StringComparer.Ordinal);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Recommendations degraded for tenant {TenantId}: {Step} failed")]
    private static partial void LogDegraded(ILogger logger, Exception exception, string step, Guid tenantId);

    private sealed record BaseItem(string Sku, double Score, string Reason, IReadOnlyDictionary<string, string> Args);

    private sealed record Blended(ProductSnapshot Product, double Score, string Reason, IReadOnlyDictionary<string, string> Args);
}
