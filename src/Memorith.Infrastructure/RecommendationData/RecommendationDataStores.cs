using System.Text.Json;
using Memorith.Core.RecommendationData;
using Memorith.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Memorith.Infrastructure.RecommendationData;

/// <summary>Reads <c>co_purchase</c> (<see cref="ICoPurchaseStore"/>). Scoped, on the scope's <see cref="MemorithDbContext"/>.</summary>
internal sealed class CoPurchaseStore(MemorithDbContext db) : ICoPurchaseStore
{
    public async Task<IReadOnlyList<CoPurchaseNeighbour>> GetNeighboursAsync(Guid tenantId, string sku, int limit, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sku) || limit <= 0)
        {
            return [];
        }

        var key = sku.Trim();
        return await db.CoPurchases.AsNoTracking()
            .Where(c => c.TenantId == tenantId && c.ProductA == key)
            .OrderByDescending(c => c.Weight).ThenByDescending(c => c.Support).ThenBy(c => c.ProductB)
            .Take(limit)
            .Select(c => new CoPurchaseNeighbour(c.ProductB, c.Weight, c.Support))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyDictionary<string, IReadOnlyList<CoPurchaseNeighbour>>> GetNeighboursAsync(
        Guid tenantId, IReadOnlyCollection<string> skus, int limitPerProduct, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(skus);
        var keys = skus.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).Distinct(StringComparer.Ordinal).ToList();
        if (keys.Count == 0 || limitPerProduct <= 0)
        {
            return new Dictionary<string, IReadOnlyList<CoPurchaseNeighbour>>(StringComparer.Ordinal);
        }

        // Each product keeps at most Recommendation:Jobs:CoPurchase:MaxNeighbours rows, so reading them all and
        // cutting per product here stays small (and is one index range scan per SKU).
        var rows = await db.CoPurchases.AsNoTracking()
            .Where(c => c.TenantId == tenantId && keys.Contains(c.ProductA))
            .Select(c => new { c.ProductA, c.ProductB, c.Weight, c.Support })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return rows
            .GroupBy(r => r.ProductA, StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<CoPurchaseNeighbour>)[.. g
                    .OrderByDescending(r => r.Weight).ThenByDescending(r => r.Support).ThenBy(r => r.ProductB, StringComparer.Ordinal)
                    .Take(limitPerProduct)
                    .Select(r => new CoPurchaseNeighbour(r.ProductB, r.Weight, r.Support))],
                StringComparer.Ordinal);
    }
}

/// <summary>Reads <c>popular_items</c> (<see cref="IPopularItemsStore"/>). Scoped, on the scope's <see cref="MemorithDbContext"/>.</summary>
internal sealed class PopularItemsStore(MemorithDbContext db) : IPopularItemsStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<PopularItemList?> GetAsync(Guid tenantId, string scope, int limit, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(scope) || limit <= 0)
        {
            return null;
        }

        var row = await db.PopularItems.AsNoTracking()
            .Where(p => p.TenantId == tenantId && p.Scope == scope)
            .Select(p => new { p.Items, p.ComputedAt })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        var items = JsonSerializer.Deserialize<List<PopularItem>>(row.Items, Json) ?? [];
        return new PopularItemList(scope, items.Count > limit ? items[..limit] : items, row.ComputedAt);
    }
}
