using System.ComponentModel;
using Memorith.Core.RecommendationData;
using Memorith.Core.Recommendations;
using Memorith.Infrastructure.Caching;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Options;

namespace Memorith.Infrastructure.Recommendations;

/// <summary>
/// A tenant's popular list for one <c>popular_items</c> scope as the read path caches it: the fallback for guests
/// without a profile and for degraded mode. Unlike a guest's list it keeps a small display copy of each product
/// (captured when the list was cached, already without inactive, removed and out-of-stock products), so that it can
/// still be served when the product rows cannot be read.
/// </summary>
[ImmutableObject(true)]
public sealed record PopularList
{
    public required string Scope { get; init; }

    /// <summary>False when the scope has not been computed (no <c>popular_items</c> row).</summary>
    public bool Exists { get; init; }

    public DateTimeOffset CachedAt { get; init; }

    /// <summary>Best first; <see cref="PopularListItem.Score"/> is normalized to 0..1 by the best item.</summary>
    public IReadOnlyList<PopularListItem> Items { get; init; } = [];
}

/// <summary>One popular product with the fields the response shows (and the filters need in degraded mode).</summary>
[ImmutableObject(true)]
public sealed record PopularListItem(
    string Sku,
    double Score,
    string? Name,
    string? Brand,
    IReadOnlyList<string> Categories,
    decimal? Price,
    decimal? SalePrice,
    string? Currency,
    string? Url,
    string? ImageUrl,
    string? Kind = null)
{
    /// <summary>The captured copy as a snapshot (degraded mode only: the id and attributes are unknown).</summary>
    public ProductSnapshot ToSnapshot(Guid tenantId) => new()
    {
        Id = Guid.Empty,
        TenantId = tenantId,
        Sku = Sku,
        Name = Name,
        Brand = Brand,
        Categories = Categories,
        Price = Price,
        SalePrice = SalePrice,
        Currency = Currency,
        Url = Url,
        ImageUrl = ImageUrl,
        Kind = Kind,
        IsActive = true,
        InStock = true,
    };
}

/// <summary>
/// Reads popular lists through HybridCache (<c>t:{tenantId}:reco:popular:{scope}</c>, <c>PopularTtl</c>, absolute).
/// Scoped: a miss reads <see cref="IPopularItemsStore"/> and the product rows on the scope's context.
/// </summary>
public sealed class PopularLists(
    HybridCache cache,
    IPopularItemsStore store,
    IProductSnapshotLoader loader,
    IOptionsMonitor<RecommendationSessionOptions> options,
    TimeProvider time)
{
    public static string Key(Guid tenantId, string scope) => CacheKeys.ForTenant(tenantId, "reco", "popular", scope);

    /// <summary>The cached (or freshly read) list of <paramref name="scope"/>; <see cref="PopularList.Exists"/> false when not computed.</summary>
    public async Task<PopularList> GetAsync(Guid tenantId, string scope, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        var o = options.CurrentValue;
        var entryOptions = new HybridCacheEntryOptions { Expiration = o.PopularTtl, LocalCacheExpiration = o.PopularTtl };
        return await cache.GetOrCreateAsync(
                Key(tenantId, scope),
                (Owner: this, TenantId: tenantId, Scope: scope, Limit: o.CachedItems),
                static (s, token) => new ValueTask<PopularList>(s.Owner.ReadAsync(s.TenantId, s.Scope, s.Limit, token)),
                entryOptions,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<PopularList> ReadAsync(Guid tenantId, string scope, int limit, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var list = await store.GetAsync(tenantId, scope, limit, cancellationToken).ConfigureAwait(false);
        if (list is null || list.Items.Count == 0)
        {
            return new PopularList { Scope = scope, Exists = list is not null, CachedAt = now };
        }

        var products = await loader.LoadAsync(tenantId, list.Items.Select(i => i.Sku), cancellationToken).ConfigureAwait(false);
        var best = list.Items.Max(i => i.Score);
        var items = new List<PopularListItem>(list.Items.Count);
        foreach (var item in list.Items)
        {
            if (products.TryGetValue(item.Sku, out var p) && p.IsActive != false && p.InStock != false && p.RemovedAt is null)
            {
                items.Add(new PopularListItem(
                    p.Sku, best > 0 ? Math.Round(item.Score / best, 6) : 0, p.Name, p.Brand, p.Categories, p.Price, p.SalePrice, p.Currency, p.Url, p.ImageUrl, p.Kind));
            }
        }

        return new PopularList { Scope = scope, Exists = true, CachedAt = now, Items = items };
    }
}
