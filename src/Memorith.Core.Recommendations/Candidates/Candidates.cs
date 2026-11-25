namespace Memorith.Core.Recommendations;

/// <summary>Which candidate provider(s) proposed a product. A merged candidate can have several.</summary>
[Flags]
public enum CandidateSource
{
    None = 0,

    /// <summary>Nearest product embeddings to the profile embedding (ANN on <c>product_embedding</c>).</summary>
    Vector = 1,

    /// <summary>Co-purchase neighbours of the context product and of recent orders (<c>co_purchase</c>).</summary>
    CoPurchase = 2,

    /// <summary>Top items in the guest's preferred categories (<c>popular_items</c>, category scope).</summary>
    Category = 4,

    /// <summary>Tenant-wide popular items: the cold-start and degraded-mode fallback (<c>popular_items</c>, global scope).</summary>
    Popular = 8,

    /// <summary>
    /// Items related to the context item through the slot's <see cref="RecommendationSettings.ContextRelation"/>
    /// (a destination's hotels, T3c.4).
    /// </summary>
    Related = 16,
}

/// <summary>A short reference to another product, e.g. the product a co-purchase candidate was bought with.</summary>
public sealed record ProductRef(string Sku, string? Name = null)
{
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Sku : Name;
}

/// <summary>
/// A product proposed by a provider, with the raw signals the provider knows. Signals a provider does not know
/// stay null; the engine treats null as 0 (and computes <see cref="VectorSimilarity"/> itself when
/// <see cref="Embedding"/> and the profile embedding are both present).
/// </summary>
public sealed record Candidate
{
    public required ProductSnapshot Product { get; init; }

    public CandidateSource Sources { get; init; }

    /// <summary>Cosine similarity between the product and profile embeddings (clamped to 0..1 when scored).</summary>
    public double? VectorSimilarity { get; init; }

    /// <summary>
    /// Co-purchase weight in 0..1 (the cosine weight <c>ICoPurchaseStore.GetNeighboursAsync</c> returns); clamped.
    /// </summary>
    public double? CoPurchaseWeight { get; init; }

    /// <summary>The product the co-purchase weight relates to (the context product or a past order).</summary>
    public ProductRef? CoPurchaseAnchor { get; init; }

    /// <summary>
    /// Raw popularity (the <c>popular_items</c> score); normalized by the largest value among the eligible candidates.
    /// </summary>
    public double? Popularity { get; init; }

    /// <summary>The product embedding, when the provider has it and did not compute <see cref="VectorSimilarity"/>.</summary>
    public ReadOnlyMemory<float> Embedding { get; init; }
}

/// <summary>What a provider is asked for. Providers must return products of <see cref="TenantId"/> only.</summary>
/// <param name="Limit">The most candidates this provider should return (from <see cref="CandidateLimits"/>).</param>
public sealed record CandidateQuery(
    Guid TenantId,
    string Slot,
    GuestProfile? Profile,
    string? ContextSku,
    int Limit,
    RecommendationSettings Settings);

/// <summary>
/// A source of candidates. Database-backed implementations live in the infrastructure layer (T3.4/T3.5); this library
/// only depends on the interface. The intended implementations: vector = ANN on <c>product_embedding</c>;
/// co-purchase = <c>ICoPurchaseStore.GetNeighboursAsync(tenant, context SKU + already-bought SKUs, limit)</c>;
/// category = <c>IPopularItemsStore</c> with <c>PopularScope.ForCategory(...)</c> for the profile's category
/// affinities; popular = <c>IPopularItemsStore</c> with the <c>global</c> scope. The stores return SKUs, so the
/// implementation loads the product rows by <c>(tenant_id, sku)</c> to build <see cref="ProductSnapshot"/>s.
/// Return an empty list when the
/// provider has nothing to offer (for example the vector provider for a guest without a profile embedding).
/// </summary>
public interface ICandidateProvider
{
    /// <summary>Name used in telemetry and in <see cref="CandidateProviderFailure"/>.</summary>
    string Name { get; }

    /// <summary>The kind of candidates it returns; selects its limit in <see cref="CandidateLimits"/>.</summary>
    CandidateSource Source { get; }

    ValueTask<IReadOnlyList<Candidate>> GetCandidatesAsync(CandidateQuery query, CancellationToken cancellationToken);
}

/// <summary>A provider that threw; the engine carries on with the other providers (degraded mode).</summary>
public sealed record CandidateProviderFailure(string Provider, string Error);

/// <summary>Merges the lists of several providers into one list with one entry per product.</summary>
public static class CandidateMerger
{
    /// <summary>
    /// Deduplicates by SKU (the key of <c>co_purchase</c> and <c>popular_items</c>; unique per tenant). For a product proposed more than once, the sources are combined, each signal
    /// keeps its largest value, the co-purchase anchor follows the largest co-purchase weight, and the first
    /// snapshot and embedding seen are kept. Order: first appearance.
    /// </summary>
    public static List<Candidate> Merge(IEnumerable<IReadOnlyList<Candidate>> lists)
    {
        ArgumentNullException.ThrowIfNull(lists);
        var merged = new List<Candidate>();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var list in lists)
        {
            foreach (var candidate in list)
            {
                if (!index.TryGetValue(candidate.Product.Sku, out var at))
                {
                    index[candidate.Product.Sku] = merged.Count;
                    merged.Add(candidate);
                    continue;
                }

                var existing = merged[at];
                var takeAnchor = (candidate.CoPurchaseWeight ?? double.MinValue) > (existing.CoPurchaseWeight ?? double.MinValue);
                merged[at] = existing with
                {
                    Sources = existing.Sources | candidate.Sources,
                    VectorSimilarity = Max(existing.VectorSimilarity, candidate.VectorSimilarity),
                    CoPurchaseWeight = Max(existing.CoPurchaseWeight, candidate.CoPurchaseWeight),
                    CoPurchaseAnchor = takeAnchor ? candidate.CoPurchaseAnchor : existing.CoPurchaseAnchor,
                    Popularity = Max(existing.Popularity, candidate.Popularity),
                    Embedding = existing.Embedding.IsEmpty ? candidate.Embedding : existing.Embedding,
                };
            }
        }

        return merged;
    }

    private static double? Max(double? a, double? b) =>
        a is null ? b : b is null ? a : Math.Max(a.Value, b.Value);
}
