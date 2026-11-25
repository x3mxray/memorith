using Memorith.Core.Tenancy;

namespace Memorith.Core.Catalog;

/// <summary>
/// A normalized product from any source, before it is tied to a tenant (output of <see cref="CatalogFieldMapper"/>).
/// Only <see cref="Sku"/> is required; a null promoted field means unknown.
/// </summary>
public sealed record ProductData
{
    public required string Sku { get; init; }

    public string? Name { get; init; }

    public string? Description { get; init; }

    public string? Brand { get; init; }

    public IReadOnlyList<string>? Categories { get; init; }

    public decimal? Price { get; init; }

    public decimal? SalePrice { get; init; }

    public string? Currency { get; init; }

    public string? Url { get; init; }

    public string? ImageUrl { get; init; }

    public bool? IsActive { get; init; }

    public bool? InStock { get; init; }

    /// <summary>The item kind (<c>destination</c>, <c>hotel</c>), lower case; null when the catalog has no kinds.</summary>
    public string? Kind { get; init; }

    /// <summary>Every other source field as a canonical JSON object (sorted keys, no nulls or empty strings).</summary>
    public string Attributes { get; init; } = "{}";

    /// <summary>SHA-256 (lowercase hex) of the canonical JSON of the whole normalized product.</summary>
    public required string ContentHash { get; init; }
}

/// <summary>
/// The canonical product row (<c>product</c>), whatever the source. Flexible schema (ADR-0014): the SKU is the
/// only required field, promoted fields are typed and nullable, and everything else lives in
/// <see cref="Attributes"/> (<c>jsonb</c>). Unique per tenant by SKU.
/// </summary>
public sealed class Product : ITenantOwned
{
    public Product(Guid id, Guid tenantId, string source, ProductData data, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentNullException.ThrowIfNull(data);
        ArgumentException.ThrowIfNullOrWhiteSpace(data.Sku);

        Id = id;
        TenantId = tenantId;
        Sku = data.Sku;
        Source = source;
        ContentHash = data.ContentHash;
        Attributes = data.Attributes;
        CreatedAt = now;
        CopyFrom(data);
        UpdatedAt = now;
    }

    // For EF Core.
    private Product()
    {
        Sku = null!;
        Source = null!;
        ContentHash = null!;
        Attributes = "{}";
    }

    public Guid Id { get; private set; }

    public Guid TenantId { get; private set; }

    public string Sku { get; private set; }

    /// <summary>Which catalog source last wrote the product, e.g. <c>json</c>.</summary>
    public string Source { get; private set; }

    public string? Name { get; private set; }

    public string? Description { get; private set; }

    public string? Brand { get; private set; }

    public string[]? Categories { get; private set; }

    public decimal? Price { get; private set; }

    public decimal? SalePrice { get; private set; }

    public string? Currency { get; private set; }

    public string? Url { get; private set; }

    public string? ImageUrl { get; private set; }

    /// <summary>Null means unknown. Inactive products are stored but never recommended.</summary>
    public bool? IsActive { get; private set; }

    /// <summary>Null means unknown, which counts as available.</summary>
    public bool? InStock { get; private set; }

    /// <summary>The item kind (<c>product.kind</c>, T3c.4); null when the catalog has no kinds.</summary>
    public string? Kind { get; private set; }

    /// <summary>Every non-promoted source field, as a JSON object (stored as <c>jsonb</c>).</summary>
    public string Attributes { get; private set; }

    public string ContentHash { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>
    /// When a full catalog sync last found the product missing from its source and deactivated it
    /// (<c>Catalog:Sync:MissingProducts = Deactivate</c>); null while the source still has it.
    /// </summary>
    public DateTimeOffset? RemovedAt { get; private set; }

    /// <summary>Recommendable as far as we know: not inactive and not out of stock (unknown counts as yes).</summary>
    public bool IsAvailable => IsActive != false && InStock != false;

    /// <summary>
    /// Applies a newer version of the same product. Returns false, and changes nothing, when the content hash
    /// is unchanged and the product is not removed. A removed product that comes back is restored with the
    /// source's values, even when they are unchanged.
    /// </summary>
    public bool Apply(string source, ProductData data, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentNullException.ThrowIfNull(data);
        if (!string.Equals(data.Sku, Sku, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Cannot apply product '{data.Sku}' to product '{Sku}'.");
        }

        if (RemovedAt is null && string.Equals(data.ContentHash, ContentHash, StringComparison.Ordinal))
        {
            return false;
        }

        RemovedAt = null;
        Source = source;
        ContentHash = data.ContentHash;
        Attributes = data.Attributes;
        CopyFrom(data);
        UpdatedAt = now;
        return true;
    }

    /// <summary>
    /// Marks the product as gone from its source: inactive (so never recommended) with <see cref="RemovedAt"/>
    /// set. The row and its embedding are kept, so facts and history that refer to it stay valid. Returns false
    /// when it is already removed.
    /// </summary>
    public bool MarkRemoved(DateTimeOffset now)
    {
        if (RemovedAt is not null)
        {
            return false;
        }

        RemovedAt = now;
        IsActive = false;
        UpdatedAt = now;
        return true;
    }

    private void CopyFrom(ProductData data)
    {
        Name = data.Name;
        Description = data.Description;
        Brand = data.Brand;
        Categories = data.Categories?.ToArray();
        Price = data.Price;
        SalePrice = data.SalePrice;
        Currency = data.Currency;
        Url = data.Url;
        ImageUrl = data.ImageUrl;
        IsActive = data.IsActive;
        InStock = data.InStock;
        Kind = data.Kind;
    }
}
