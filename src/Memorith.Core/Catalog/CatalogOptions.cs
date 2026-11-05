namespace Memorith.Core.Catalog;

/// <summary>
/// The <c>Catalog</c> configuration section: how a source's raw records map to the canonical
/// <see cref="Product"/> (ADR-0014). Field names are matched case-insensitively; attributes keep the
/// spelling the source uses.
/// </summary>
public sealed class CatalogOptions
{
    public const string SectionName = "Catalog";

    /// <summary>Which <see cref="ICatalogSource"/> feeds the catalog, e.g. <c>json</c>. Stored on each product row.</summary>
    public string Source { get; set; } = "json";

    /// <summary>Source field (or dotted JSON path) for each promoted field. Only <see cref="CatalogFieldMap.Id"/> is required.</summary>
    public CatalogFieldMap FieldMap { get; set; } = new();

    /// <summary>Source fields whose string values are split into string arrays.</summary>
    public CatalogSplitOptions Split { get; set; } = new();

    /// <summary>Top-level source fields that are dropped and never reach <c>attributes</c>.</summary>
    public List<string> Ignore { get; } = [];

    /// <summary>Which fields make up a product's embedding text (<see cref="ProductEmbeddingText"/>).</summary>
    public CatalogEmbeddingOptions Embedding { get; set; } = new();

    /// <summary>
    /// Attributes (by source name, case-insensitive) that facts, profile filters and the admin playground may refer
    /// to, e.g. <c>olfactoryFamily</c> for "prefers Ambery fragrances" (ADR-0014). Read by the recommendation engine.
    /// </summary>
    public List<string> FilterableAttributes { get; } = [];
}

/// <summary>The <c>Catalog:Embedding</c> section.</summary>
public sealed class CatalogEmbeddingOptions
{
    /// <summary>The fields used when <see cref="Fields"/> is empty: name, brand, categories, description.</summary>
    public static readonly IReadOnlyList<string> DefaultFields = ["name", "brand", "categories", "description"];

    /// <summary>
    /// Fields of the embedding text, in order: a promoted field (<c>sku</c>, <c>name</c>, <c>brand</c>,
    /// <c>categories</c>, <c>description</c>) or an attribute by its source name, matched case-insensitively.
    /// Empty means <see cref="DefaultFields"/> (configuration binding appends to a list, so the defaults are
    /// not pre-filled here).
    /// </summary>
    public List<string> Fields { get; } = [];

    /// <summary>The configured fields, or the defaults when none are configured.</summary>
    public IReadOnlyList<string> EffectiveFields => Fields.Count > 0 ? Fields : DefaultFields;
}

/// <summary>
/// Where each promoted field comes from. A value is a top-level source field name (<c>sku</c>) or a dotted
/// path into nested objects (<c>pricing.amount</c>, optionally prefixed with <c>$.</c>). Null or empty means
/// "not mapped": the promoted field stays unknown (null). The defaults fit a flat camelCase feed.
/// </summary>
public sealed class CatalogFieldMap
{
    /// <summary>The product identifier. The only required field: a record without it is reported and skipped.</summary>
    public string? Id { get; set; } = "sku";

    public string? Name { get; set; } = "name";

    public string? Description { get; set; } = "description";

    public string? Brand { get; set; } = "brand";

    /// <summary>A string array, or a string that is split if the field is listed in <see cref="CatalogOptions.Split"/>.</summary>
    public string? Categories { get; set; } = "categories";

    public string? Price { get; set; } = "price";

    public string? SalePrice { get; set; } = "salePrice";

    public string? Currency { get; set; } = "currency";

    public string? Url { get; set; } = "url";

    /// <summary>Maps to <see cref="Product.ImageUrl"/>.</summary>
    public string? Image { get; set; } = "image";

    public string? IsActive { get; set; } = "isActive";

    /// <summary>Missing means unknown, which counts as available.</summary>
    public string? InStock { get; set; } = "inStock";
}

/// <summary>The <c>Catalog:Split</c> section.</summary>
public sealed class CatalogSplitOptions
{
    public string Separator { get; set; } = ",";

    /// <summary>Source field names (top-level) whose string values become arrays. Items are trimmed; empty items are dropped.</summary>
    public List<string> Fields { get; } = [];
}
