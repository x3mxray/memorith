using Memorith.Core.Catalog;
using Memorith.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Memorith.Infrastructure.Ask;

/// <summary>
/// Reads the tenant's active catalog items for Ask (T4d.11): not inactive and not removed from the source (stock
/// doesn't matter for a question), of the configured kinds, in a stable order (kind, name, id) so the rendered prompt
/// stays byte-identical while the catalog doesn't change. Read-only, one query; no cache, since a model call follows.
/// </summary>
public sealed class AskCatalogLoader(MemorithDbContext db)
{
    private const string ByteOrder = "C";

    /// <summary>
    /// At most <paramref name="max"/> + 1 items (one more tells the caller the catalog was cut) of
    /// <paramref name="kinds"/> (empty: every kind).
    /// </summary>
    public async Task<List<Product>> LoadAsync(Guid tenantId, IReadOnlyCollection<string> kinds, int max, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(kinds);
        var query = db.Products.AsNoTracking()
            .Where(p => p.TenantId == tenantId && p.IsActive != false && p.RemovedAt == null);
        if (kinds.Count > 0)
        {
            // Kinds are stored in lower case (CatalogFieldMapper.NormalizeKind).
            var names = kinds.Select(k => CatalogFieldMapper.NormalizeKind(k)).OfType<string>().ToList();
            query = query.Where(p => p.Kind != null && names.Contains(p.Kind));
        }

        // Byte order ("C" collation), not the database's locale: the same catalog renders the same prompt everywhere.
        return await query
            .OrderBy(p => EF.Functions.Collate(p.Kind, ByteOrder))
            .ThenBy(p => EF.Functions.Collate(p.Name, ByteOrder))
            .ThenBy(p => EF.Functions.Collate(p.Sku, ByteOrder))
            .Take(max + 1)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }
}
