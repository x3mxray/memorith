using Memorith.Core.Recommendations;

namespace Memorith.TestKit.Recommendations;

/// <summary>
/// A candidate provider that returns whatever the test gives it (a fixed list or a function of the query), records
/// the queries it received, and can be told to throw.
/// </summary>
public sealed class InMemoryCandidateProvider(
    string name,
    CandidateSource source,
    Func<CandidateQuery, IEnumerable<Candidate>> candidates) : ICandidateProvider
{
    private readonly List<CandidateQuery> _queries = [];

    public InMemoryCandidateProvider(string name, CandidateSource source, IEnumerable<Candidate> candidates)
        : this(name, source, _ => candidates)
    {
    }

    public string Name => name;

    public CandidateSource Source => source;

    public IReadOnlyList<CandidateQuery> Queries => _queries;

    /// <summary>When set, every call throws this exception.</summary>
    public Exception? Throw { get; set; }

    public ValueTask<IReadOnlyList<Candidate>> GetCandidatesAsync(CandidateQuery query, CancellationToken cancellationToken)
    {
        lock (_queries)
        {
            _queries.Add(query);
        }

        if (Throw is { } exception)
        {
            throw exception;
        }

        IReadOnlyList<Candidate> result = [.. candidates(query).Take(query.Limit)];
        return ValueTask.FromResult(result);
    }
}

/// <summary>
/// Vector candidates in memory: brute-force cosine between the profile embedding and each product embedding, best
/// first. Returns nothing for a guest without a profile embedding, like the pgvector provider will.
/// </summary>
public sealed class InMemoryVectorCandidateProvider(IEnumerable<(ProductSnapshot Product, float[] Embedding)> products) : ICandidateProvider
{
    private readonly (ProductSnapshot Product, float[] Embedding)[] _products = [.. products];

    public string Name => "vector-in-memory";

    public CandidateSource Source => CandidateSource.Vector;

    public ValueTask<IReadOnlyList<Candidate>> GetCandidatesAsync(CandidateQuery query, CancellationToken cancellationToken)
    {
        if (query.Profile is not { HasEmbedding: true } profile)
        {
            return ValueTask.FromResult<IReadOnlyList<Candidate>>([]);
        }

        IReadOnlyList<Candidate> result =
        [
            .. _products
                .Where(p => p.Product.TenantId == query.TenantId)
                .Select(p => new Candidate
                {
                    Product = p.Product,
                    Sources = CandidateSource.Vector,
                    VectorSimilarity = Scorer.Cosine(profile.Embedding.Span, p.Embedding),
                })
                .OrderByDescending(c => c.VectorSimilarity)
                .Take(query.Limit),
        ];
        return ValueTask.FromResult(result);
    }
}

/// <summary>
/// Co-purchase candidates in memory: neighbours of the context SKU and of the guest's already-bought SKUs, from a
/// weighted pair list (both directions).
/// </summary>
public sealed class InMemoryCoPurchaseCandidateProvider(
    IEnumerable<ProductSnapshot> products,
    IEnumerable<(string SkuA, string SkuB, double Weight)> pairs) : ICandidateProvider
{
    private readonly Dictionary<string, ProductSnapshot> _bySku = products.ToDictionary(p => p.Sku, StringComparer.Ordinal);
    private readonly (string SkuA, string SkuB, double Weight)[] _pairs = [.. pairs];

    public string Name => "co-purchase-in-memory";

    public CandidateSource Source => CandidateSource.CoPurchase;

    public ValueTask<IReadOnlyList<Candidate>> GetCandidatesAsync(CandidateQuery query, CancellationToken cancellationToken)
    {
        var anchors = new List<string>();
        if (query.ContextSku is { } context)
        {
            anchors.Add(context);
        }

        anchors.AddRange(query.Profile?.Filters.AlreadyBought ?? []);
        var best = new Dictionary<string, (double Weight, string Anchor)>(StringComparer.Ordinal);
        foreach (var anchor in anchors)
        {
            foreach (var (a, b, weight) in _pairs)
            {
                var other = a == anchor ? b : b == anchor ? a : null;
                if (other is not null && (!best.TryGetValue(other, out var current) || weight > current.Weight))
                {
                    best[other] = (weight, anchor);
                }
            }
        }

        IReadOnlyList<Candidate> result =
        [
            .. best
                .Where(kv => _bySku.TryGetValue(kv.Key, out var p) && p.TenantId == query.TenantId)
                .OrderByDescending(kv => kv.Value.Weight)
                .Take(query.Limit)
                .Select(kv => new Candidate
                {
                    Product = _bySku[kv.Key],
                    Sources = CandidateSource.CoPurchase,
                    CoPurchaseWeight = kv.Value.Weight,
                    CoPurchaseAnchor = new ProductRef(kv.Value.Anchor, _bySku.GetValueOrDefault(kv.Value.Anchor)?.Name),
                }),
        ];
        return ValueTask.FromResult(result);
    }
}

/// <summary>
/// Popular candidates in memory. With <see cref="CandidateSource.Category"/> it returns the most popular products in
/// the guest's category affinities; with <see cref="CandidateSource.Popular"/> the most popular overall.
/// </summary>
public sealed class InMemoryPopularCandidateProvider(
    CandidateSource source,
    IEnumerable<(ProductSnapshot Product, double Popularity)> products) : ICandidateProvider
{
    private readonly (ProductSnapshot Product, double Popularity)[] _products = [.. products];

    public string Name => source == CandidateSource.Category ? "category-in-memory" : "popular-in-memory";

    public CandidateSource Source => source;

    public ValueTask<IReadOnlyList<Candidate>> GetCandidatesAsync(CandidateQuery query, CancellationToken cancellationToken)
    {
        var pool = _products.Where(p => p.Product.TenantId == query.TenantId);
        if (source == CandidateSource.Category)
        {
            var categories = (query.Profile?.TopAffinities ?? [])
                .Where(a => string.Equals(a.Field, ProductFields.Category, StringComparison.OrdinalIgnoreCase))
                .Select(a => a.Value)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            pool = pool.Where(p => p.Product.Categories.Any(categories.Contains));
        }

        IReadOnlyList<Candidate> result =
        [
            .. pool
                .OrderByDescending(p => p.Popularity)
                .Take(query.Limit)
                .Select(p => new Candidate { Product = p.Product, Sources = source, Popularity = p.Popularity }),
        ];
        return ValueTask.FromResult(result);
    }
}

/// <summary>A settings provider that always returns the same settings.</summary>
public sealed class FixedSettingsProvider(RecommendationSettings settings) : IRecommendationSettingsProvider
{
    public FixedSettingsProvider()
        : this(RecommendationSettings.Default)
    {
    }

    public RecommendationSettings Get(Guid tenantId, string slot) => settings;
}
