namespace Memorith.Core.RecommendationData;

/// <summary>A product bought together with another one (from <c>co_purchase</c>).</summary>
/// <param name="Sku">The neighbour's SKU.</param>
/// <param name="Weight">Cosine similarity of the two products' order sets, in (0, 1].</param>
/// <param name="Support">Orders that contained both.</param>
public sealed record CoPurchaseNeighbour(string Sku, double Weight, int Support);

/// <summary>One ranked entry of a popular-items list.</summary>
public sealed record PopularItem(string Sku, double Score);

/// <summary>A tenant's popular items for one scope, best first.</summary>
public sealed record PopularItemList(string Scope, IReadOnlyList<PopularItem> Items, DateTimeOffset ComputedAt);

/// <summary>
/// Read access to <c>co_purchase</c> for the recommendation engine's co-purchase candidates and the PDP context
/// blend (architecture §5.2–5.3). Reads only precomputed rows: no computation on the read path.
/// </summary>
/// <remarks>Queries run in the caller's tenant scope (the tenant query filter applies) and also filter by
/// <c>tenantId</c> explicitly.</remarks>
public interface ICoPurchaseStore
{
    /// <summary>The strongest neighbours of <paramref name="sku"/>, best first (empty when there are none).</summary>
    Task<IReadOnlyList<CoPurchaseNeighbour>> GetNeighboursAsync(Guid tenantId, string sku, int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// The strongest neighbours of each of <paramref name="skus"/> (e.g. a guest's recent orders), at most
    /// <paramref name="limitPerProduct"/> each, best first, in one query. SKUs without neighbours are absent.
    /// </summary>
    Task<IReadOnlyDictionary<string, IReadOnlyList<CoPurchaseNeighbour>>> GetNeighboursAsync(
        Guid tenantId, IReadOnlyCollection<string> skus, int limitPerProduct, CancellationToken cancellationToken = default);
}

/// <summary>Read access to <c>popular_items</c>: the fallback lists for cold-start guests and degraded mode.</summary>
/// <remarks>Queries run in the caller's tenant scope (the tenant query filter applies) and also filter by
/// <c>tenantId</c> explicitly.</remarks>
public interface IPopularItemsStore
{
    /// <summary>
    /// The top <paramref name="limit"/> items of <paramref name="scope"/> (<see cref="PopularScope.Global"/> or
    /// <see cref="PopularScope.ForCategory"/>), or null when the scope has not been computed.
    /// </summary>
    Task<PopularItemList?> GetAsync(Guid tenantId, string scope, int limit, CancellationToken cancellationToken = default);
}
