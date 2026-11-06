using Memorith.Core.Catalog;
using Memorith.Core.RecommendationData;
using Memorith.Core.Recommendations;
using Memorith.Core.Tenancy;
using Memorith.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Pgvector;

namespace Memorith.Infrastructure.Recommendations;

/// <summary>
/// Base of the database-backed candidate providers. The engine runs its providers in parallel and a
/// <see cref="MemorithDbContext"/> is not thread-safe, so each call runs in its own DI scope (its own context and
/// pooled connection) with the scope's tenant set to the query's tenant. Singletons.
/// </summary>
internal abstract class ScopedCandidateProvider(IServiceScopeFactory scopes) : ICandidateProvider
{
    public abstract string Name { get; }

    public abstract CandidateSource Source { get; }

    public async ValueTask<IReadOnlyList<Candidate>> GetCandidatesAsync(CandidateQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Limit <= 0 || !AppliesTo(query))
        {
            return [];
        }

        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            scope.ServiceProvider.GetRequiredService<TenantContext>().SetTenant(query.TenantId);
            return await GetAsync(scope.ServiceProvider, query, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>False when the provider has nothing to offer for this query (no database round trip).</summary>
    protected virtual bool AppliesTo(CandidateQuery query) => true;

    protected abstract Task<IReadOnlyList<Candidate>> GetAsync(IServiceProvider services, CandidateQuery query, CancellationToken cancellationToken);

    protected static IProductSnapshotLoader Loader(IServiceProvider services) => services.GetRequiredService<IProductSnapshotLoader>();
}

/// <summary>
/// Nearest products to the profile embedding: cosine distance on <c>product_embedding</c> (HNSW,
/// <c>vector_cosine_ops</c>), the tenant's active, not removed, not out-of-stock products only. Raw SQL, as
/// <c>FactSearch</c>, because the domain keeps vectors as <see cref="ReadOnlyMemory{T}"/>.
/// </summary>
internal sealed class VectorCandidateProvider(IServiceScopeFactory scopes) : ScopedCandidateProvider(scopes)
{
    public override string Name => "vector";

    public override CandidateSource Source => CandidateSource.Vector;

    // A profile embedded by a model with another dimension cannot be compared (pgvector would throw).
    protected override bool AppliesTo(CandidateQuery query) =>
        query.Profile is { HasEmbedding: true } profile && profile.Embedding.Length == ProductEmbedding.EmbeddingDimensions;

    protected override async Task<IReadOnlyList<Candidate>> GetAsync(IServiceProvider services, CandidateQuery query, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<MemorithDbContext>();
        var vector = new Vector(query.Profile!.Embedding);
        var tenantId = query.TenantId;
        var limit = query.Limit;
        var rows = await db.Database
            .SqlQuery<ProductDistance>($"""
                SELECT p.sku AS "Sku", (e.embedding <=> {vector}) AS "Distance"
                FROM product_embedding e
                JOIN product p ON p.id = e.product_id
                WHERE e.tenant_id = {tenantId} AND p.tenant_id = {tenantId}
                  AND p.removed_at IS NULL AND p.is_active IS DISTINCT FROM FALSE AND p.in_stock IS DISTINCT FROM FALSE
                ORDER BY e.embedding <=> {vector}
                LIMIT {limit}
                """)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return [];
        }

        var products = await Loader(services).LoadAsync(tenantId, rows.Select(r => r.Sku), cancellationToken).ConfigureAwait(false);
        var candidates = new List<Candidate>(rows.Count);
        foreach (var row in rows)
        {
            if (products.TryGetValue(row.Sku, out var product))
            {
                candidates.Add(new Candidate
                {
                    Product = product,
                    Sources = CandidateSource.Vector,
                    VectorSimilarity = 1.0 - row.Distance,
                });
            }
        }

        return candidates;
    }
}

/// <summary>A row of the vector query (an unmapped <c>SqlQuery</c> type).</summary>
internal sealed class ProductDistance
{
    public string Sku { get; set; } = string.Empty;

    public double Distance { get; set; }
}

/// <summary>
/// Co-purchase neighbours (<see cref="ICoPurchaseStore"/>, one query) of the context product and of the guest's most
/// recent orders (<see cref="ProfileFilters.AlreadyBought"/>, at most <see cref="RecommendationSessionOptions.MaxOrderAnchors"/>).
/// A neighbour of several anchors keeps its strongest weight; the context product wins ties, so its explanation is
/// "bought together with". The anchors' names are loaded with the neighbours for the explanation.
/// </summary>
internal sealed class CoPurchaseCandidateProvider(IServiceScopeFactory scopes, IOptionsMonitor<RecommendationSessionOptions> options)
    : ScopedCandidateProvider(scopes)
{
    public override string Name => "co_purchase";

    public override CandidateSource Source => CandidateSource.CoPurchase;

    protected override bool AppliesTo(CandidateQuery query) => Anchors(query).Count > 0;

    protected override async Task<IReadOnlyList<Candidate>> GetAsync(IServiceProvider services, CandidateQuery query, CancellationToken cancellationToken)
    {
        var anchors = Anchors(query);
        var neighbours = await services.GetRequiredService<ICoPurchaseStore>()
            .GetNeighboursAsync(query.TenantId, anchors, query.Limit, cancellationToken)
            .ConfigureAwait(false);

        var best = new Dictionary<string, (double Weight, string Anchor)>(StringComparer.Ordinal);
        foreach (var anchor in anchors)
        {
            if (!neighbours.TryGetValue(anchor, out var list))
            {
                continue;
            }

            foreach (var neighbour in list)
            {
                if (!best.TryGetValue(neighbour.Sku, out var known) || neighbour.Weight > known.Weight)
                {
                    best[neighbour.Sku] = (neighbour.Weight, anchor);
                }
            }
        }

        if (best.Count == 0)
        {
            return [];
        }

        var top = best.OrderByDescending(b => b.Value.Weight).ThenBy(b => b.Key, StringComparer.Ordinal).Take(query.Limit).ToList();
        var products = await Loader(services)
            .LoadAsync(query.TenantId, top.Select(t => t.Key).Concat(top.Select(t => t.Value.Anchor)), cancellationToken)
            .ConfigureAwait(false);

        var candidates = new List<Candidate>(top.Count);
        foreach (var (sku, (weight, anchor)) in top)
        {
            if (products.TryGetValue(sku, out var product))
            {
                candidates.Add(new Candidate
                {
                    Product = product,
                    Sources = CandidateSource.CoPurchase,
                    CoPurchaseWeight = weight,
                    CoPurchaseAnchor = new ProductRef(anchor, products.TryGetValue(anchor, out var a) ? a.Name : null),
                });
            }
        }

        return candidates;
    }

    private List<string> Anchors(CandidateQuery query)
    {
        var anchors = new List<string>();
        if (!string.IsNullOrWhiteSpace(query.ContextSku))
        {
            anchors.Add(query.ContextSku.Trim());
        }

        if (query.Profile is { } profile)
        {
            foreach (var sku in profile.Filters.AlreadyBought.Take(options.CurrentValue.MaxOrderAnchors))
            {
                if (!string.IsNullOrWhiteSpace(sku) && !anchors.Contains(sku.Trim(), StringComparer.Ordinal))
                {
                    anchors.Add(sku.Trim());
                }
            }
        }

        return anchors;
    }
}

/// <summary>
/// Top items in the guest's preferred categories: <see cref="IPopularItemsStore"/> with
/// <see cref="PopularScope.ForCategory"/> for the strongest category affinities (at most
/// <see cref="RecommendationSessionOptions.MaxCategoryScopes"/>). A product in several of them keeps its best score.
/// </summary>
internal sealed class CategoryCandidateProvider(IServiceScopeFactory scopes, IOptionsMonitor<RecommendationSessionOptions> options)
    : ScopedCandidateProvider(scopes)
{
    public override string Name => "category";

    public override CandidateSource Source => CandidateSource.Category;

    protected override bool AppliesTo(CandidateQuery query) => Categories(query).Count > 0;

    protected override async Task<IReadOnlyList<Candidate>> GetAsync(IServiceProvider services, CandidateQuery query, CancellationToken cancellationToken)
    {
        var store = services.GetRequiredService<IPopularItemsStore>();
        var best = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var category in Categories(query))
        {
            var list = await store.GetAsync(query.TenantId, PopularScope.ForCategory(category), query.Limit, cancellationToken).ConfigureAwait(false);
            foreach (var item in list?.Items ?? [])
            {
                if (!best.TryGetValue(item.Sku, out var score) || item.Score > score)
                {
                    best[item.Sku] = item.Score;
                }
            }
        }

        return await PopularCandidateProvider.ToCandidatesAsync(services, query, best, CandidateSource.Category, cancellationToken).ConfigureAwait(false);
    }

    private List<string> Categories(CandidateQuery query) =>
        query.Profile is not { } profile
            ? []
            : [.. profile.TopAffinities
                .Where(a => (string.Equals(a.Field, ProductFields.Category, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(a.Field, "categories", StringComparison.OrdinalIgnoreCase))
                    && !string.IsNullOrWhiteSpace(a.Value))
                .OrderByDescending(a => a.Score)
                .Select(a => a.Value.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(options.CurrentValue.MaxCategoryScopes)];
}

/// <summary>Tenant-wide popular items (<see cref="IPopularItemsStore"/>, global scope): cold start and degraded mode.</summary>
internal sealed class PopularCandidateProvider(IServiceScopeFactory scopes) : ScopedCandidateProvider(scopes)
{
    public override string Name => "popular";

    public override CandidateSource Source => CandidateSource.Popular;

    protected override async Task<IReadOnlyList<Candidate>> GetAsync(IServiceProvider services, CandidateQuery query, CancellationToken cancellationToken)
    {
        var list = await services.GetRequiredService<IPopularItemsStore>()
            .GetAsync(query.TenantId, PopularScope.Global, query.Limit, cancellationToken)
            .ConfigureAwait(false);
        var scores = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var item in list?.Items ?? [])
        {
            scores.TryAdd(item.Sku, item.Score);
        }

        return await ToCandidatesAsync(services, query, scores, CandidateSource.Popular, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<IReadOnlyList<Candidate>> ToCandidatesAsync(
        IServiceProvider services, CandidateQuery query, Dictionary<string, double> scores, CandidateSource source, CancellationToken cancellationToken)
    {
        if (scores.Count == 0)
        {
            return [];
        }

        var top = scores.OrderByDescending(s => s.Value).ThenBy(s => s.Key, StringComparer.Ordinal).Take(query.Limit).ToList();
        var products = await Loader(services).LoadAsync(query.TenantId, top.Select(t => t.Key), cancellationToken).ConfigureAwait(false);
        var candidates = new List<Candidate>(top.Count);
        foreach (var (sku, score) in top)
        {
            if (products.TryGetValue(sku, out var product))
            {
                candidates.Add(new Candidate { Product = product, Sources = source, Popularity = score });
            }
        }

        return candidates;
    }
}
