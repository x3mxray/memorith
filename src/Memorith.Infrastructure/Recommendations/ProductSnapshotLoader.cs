using Memorith.Core.Recommendations;
using Memorith.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Memorith.Infrastructure.Recommendations;

/// <summary>
/// Loads the engine's view of products (<see cref="ProductSnapshot"/>) by SKU, in one query on the unique index
/// <c>(tenant_id, sku)</c>. Used by the candidate providers (the stores return SKUs) and by the read path's live
/// stock/price/active re-check. Scoped, on the scope's <see cref="MemorithDbContext"/>; not thread-safe.
/// </summary>
public interface IProductSnapshotLoader
{
    /// <summary>The current rows of <paramref name="skus"/> (unknown SKUs are absent), keyed by SKU (ordinal).</summary>
    Task<IReadOnlyDictionary<string, ProductSnapshot>> LoadAsync(Guid tenantId, IEnumerable<string> skus, CancellationToken cancellationToken = default);
}

internal sealed class ProductSnapshotLoader(MemorithDbContext db) : IProductSnapshotLoader
{
    private static readonly IReadOnlyDictionary<string, ProductSnapshot> Empty = new Dictionary<string, ProductSnapshot>(StringComparer.Ordinal);

    public async Task<IReadOnlyDictionary<string, ProductSnapshot>> LoadAsync(Guid tenantId, IEnumerable<string> skus, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(skus);
        var keys = skus.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).Distinct(StringComparer.Ordinal).ToList();
        if (keys.Count == 0)
        {
            return Empty;
        }

        // Everything the filters, scoring and the response need; the description and the content hash stay behind.
        var rows = await db.Products.AsNoTracking()
            .Where(p => p.TenantId == tenantId && keys.Contains(p.Sku))
            .Select(p => new
            {
                p.Id,
                p.TenantId,
                p.Sku,
                p.Name,
                p.Brand,
                p.Categories,
                p.Price,
                p.SalePrice,
                p.Currency,
                p.Url,
                p.ImageUrl,
                p.IsActive,
                p.InStock,
                p.RemovedAt,
                p.CreatedAt,
                p.Kind,
                p.Attributes,
            })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var result = new Dictionary<string, ProductSnapshot>(rows.Count, StringComparer.Ordinal);
        foreach (var p in rows)
        {
            result[p.Sku] = new ProductSnapshot
            {
                Id = p.Id,
                TenantId = p.TenantId,
                Sku = p.Sku,
                Name = p.Name,
                Brand = p.Brand,
                Categories = p.Categories ?? [],
                Price = p.Price,
                SalePrice = p.SalePrice,
                Currency = p.Currency,
                Url = p.Url,
                ImageUrl = p.ImageUrl,
                IsActive = p.IsActive,
                InStock = p.InStock,
                RemovedAt = p.RemovedAt,
                // As ProductSnapshot.From: the row's creation time stands in for the publish time (recency factor).
                PublishedAt = p.CreatedAt,
                Kind = p.Kind,
                Attributes = ProductSnapshot.ParseAttributes(p.Attributes),
            };
        }

        return result;
    }
}
