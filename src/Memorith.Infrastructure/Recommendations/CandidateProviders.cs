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

    /// <summary>The slot's kinds as stored (lower case); empty for every kind.</summary>
    internal static string[] KindsOf(RecommendationSettings settings) =>
        [.. settings.Kinds.Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => k.Trim().ToLowerInvariant()).Distinct(StringComparer.Ordinal)];
}

/// <summary>
/// Items related to the context item through the slot's <see cref="RecommendationSettings.ContextRelation"/> (a
/// destination's hotels, T3c.4), so they are candidates however they rank by vector. With a profile embedding each
/// carries its vector similarity.
/// </summary>
internal sealed class RelatedCandidateProvider(IServiceScopeFactory scopes) : ScopedCandidateProvider(scopes)
{
    public override string Name => "related";

    public override CandidateSource Source => CandidateSource.Related;

    protected override bool AppliesTo(CandidateQuery query) =>
        !string.IsNullOrWhiteSpace(query.Settings.ContextRelation) && !string.IsNullOrWhiteSpace(query.ContextSku);

    protected override async Task<IReadOnlyList<Candidate>> GetAsync(IServiceProvider services, CandidateQuery query, CancellationToken cancellationToken)
    {
        var profile = query.Profile is { HasEmbedding: true } p && p.Embedding.Length == ProductEmbedding.EmbeddingDimensions ? p.Embedding : (ReadOnlyMemory<float>?)null;
        var rows = await services.GetRequiredService<RelatedItemsQuery>()
            .FindAsync(query.TenantId, query.Settings.ContextRelation!, query.ContextSku!.Trim(), KindsOf(query.Settings), query.Limit, profile, cancellationToken)
            .ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return [];
        }

        var products = await Loader(services).LoadAsync(query.TenantId, rows.Select(r => r.Sku), cancellationToken).ConfigureAwait(false);
        var candidates = new List<Candidate>(rows.Count);
        foreach (var row in rows)
        {
            if (products.TryGetValue(row.Sku, out var product))
            {
                candidates.Add(new Candidate
                {
                    Product = product,
                    Sources = CandidateSource.Related,
                    VectorSimilarity = row.Distance is { } distance ? 1.0 - distance : null,
                });
            }
        }

        return candidates;
    }
}

/// <summary>
/// Finds the tenant's recommendable items whose relation attribute holds an id: a value equal to
/// it, or an array containing it (attribute name and value compared ignoring case, as the hard filter does).
/// Scoped, on the scope's <see cref="MemorithDbContext"/>. Used by <see cref="RelatedCandidateProvider"/> and by the
/// read path for a guest without a profile.
/// </summary>
public sealed class RelatedItemsQuery(MemorithDbContext db)
{
    public async Task<IReadOnlyList<RelatedItemRow>> FindAsync(
        Guid tenantId, string relation, string contextId, string[] kinds, int limit, ReadOnlyMemory<float>? profile, CancellationToken cancellationToken)
    {
        if (limit <= 0)
        {
            return [];
        }

        // The relation's key is matched ignoring case (attributes keep the source's spelling); $$ keeps the jsonb path
        // literal '{}' out of the interpolation holes.
        if (profile is { } embedding)
        {
            var vector = new Vector(embedding);
            return await db.Database
                .SqlQuery<RelatedItemRow>($$"""
                    SELECT p.sku AS "Sku", (e.embedding <=> {{vector}}) AS "Distance"
                    FROM product p
                    LEFT JOIN product_embedding e ON e.product_id = p.id
                    WHERE p.tenant_id = {{tenantId}}
                      AND p.removed_at IS NULL AND p.is_active IS DISTINCT FROM FALSE AND p.in_stock IS DISTINCT FROM FALSE
                      AND (cardinality({{kinds}}) = 0 OR p.kind = ANY({{kinds}}))
                      AND EXISTS (
                        SELECT 1 FROM jsonb_each(p.attributes) a
                        WHERE lower(a.key) = lower({{relation}})
                          AND (lower(a.value #>> '{}') = lower({{contextId}})
                               OR (jsonb_typeof(a.value) = 'array'
                                   AND EXISTS (SELECT 1 FROM jsonb_array_elements_text(a.value) x WHERE lower(x) = lower({{contextId}})))))
                    ORDER BY (e.embedding <=> {{vector}}) NULLS LAST, p.sku
                    LIMIT {{limit}}
                    """)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        return await db.Database
            .SqlQuery<RelatedItemRow>($$"""
                SELECT p.sku AS "Sku", NULL::double precision AS "Distance"
                FROM product p
                WHERE p.tenant_id = {{tenantId}}
                  AND p.removed_at IS NULL AND p.is_active IS DISTINCT FROM FALSE AND p.in_stock IS DISTINCT FROM FALSE
                  AND (cardinality({{kinds}}) = 0 OR p.kind = ANY({{kinds}}))
                  AND EXISTS (
                    SELECT 1 FROM jsonb_each(p.attributes) a
                    WHERE lower(a.key) = lower({{relation}})
                      AND (lower(a.value #>> '{}') = lower({{contextId}})
                           OR (jsonb_typeof(a.value) = 'array'
                               AND EXISTS (SELECT 1 FROM jsonb_array_elements_text(a.value) x WHERE lower(x) = lower({{contextId}})))))
                ORDER BY p.sku
                LIMIT {{limit}}
                """)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }
}

/// <summary>A row of <see cref="RelatedItemsQuery"/> (an unmapped <c>SqlQuery</c> type).</summary>
public sealed class RelatedItemRow
{
    public string Sku { get; set; } = string.Empty;

    /// <summary>Cosine distance to the profile embedding; null without a profile embedding or an item embedding.</summary>
    public double? Distance { get; set; }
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

        // A kind-scoped slot (T3c.4) searches only its kinds, so other kinds never crowd its candidates out.
        var kinds = KindsOf(query.Settings);
        var rows = await db.Database
            .SqlQuery<ProductDistance>($"""
                SELECT p.sku AS "Sku", (e.embedding <=> {vector}) AS "Distance"
                FROM product_embedding e
                JOIN product p ON p.id = e.product_id
                WHERE e.tenant_id = {tenantId} AND p.tenant_id = {tenantId}
                  AND p.removed_at IS NULL AND p.is_active IS DISTINCT FROM FALSE AND p.in_stock IS DISTINCT FROM FALSE
                  AND (cardinality({kinds}) = 0 OR p.kind = ANY({kinds}))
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
