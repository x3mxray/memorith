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

    /// <summary>
    /// The item kind of a record whose kind field (<see cref="CatalogFieldMap.Kind"/>) is missing and whose source
    /// gives none (<see cref="CatalogRecord.Kind"/>). Null leaves such items without a kind (a retail catalog).
    /// </summary>
    public string? DefaultKind { get; set; }

    /// <summary>
    /// Per item kind (T3c.4, ADR-0015): overrides of the field map, split fields, ignored fields, embedding fields and
    /// filterable attributes, applied to records of that kind (<see cref="ForKind"/>).
    /// </summary>
    public Dictionary<string, CatalogKindOptions> Kinds { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Every filterable attribute: <see cref="FilterableAttributes"/> plus those of every kind, without duplicates
    /// (ignoring case). Attribute names are per item, so one list serves the engine for all kinds.
    /// </summary>
    public IReadOnlyList<string> AllFilterableAttributes =>
        [.. FilterableAttributes.Concat(Kinds.Values.SelectMany(k => k.FilterableAttributes))
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Select(a => a.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// The effective options for items of <paramref name="kind"/>: this section with the kind's overrides applied
    /// (field map per field; a non-empty list replaces the base list). Returns this instance when the kind has no
    /// overrides. The result has no <see cref="Kinds"/> of its own.
    /// </summary>
    public CatalogOptions ForKind(string? kind)
    {
        if (string.IsNullOrWhiteSpace(kind) || !Kinds.TryGetValue(kind.Trim(), out var overrides))
        {
            return this;
        }

        var result = new CatalogOptions
        {
            Source = Source,
            FieldMap = overrides.FieldMap.ApplyTo(FieldMap),
            Split = new CatalogSplitOptions { Separator = overrides.Split.Separator ?? Split.Separator },
            Embedding = new CatalogEmbeddingOptions(),
            DefaultKind = DefaultKind,
        };
        result.Split.Fields.AddRange(overrides.Split.Fields.Count > 0 ? overrides.Split.Fields : Split.Fields);
        result.Ignore.AddRange(overrides.Ignore.Count > 0 ? overrides.Ignore : Ignore);
        result.Embedding.Fields.AddRange(overrides.Embedding.Fields.Count > 0 ? overrides.Embedding.Fields : Embedding.Fields);
        result.FilterableAttributes.AddRange(overrides.FilterableAttributes.Count > 0 ? overrides.FilterableAttributes : FilterableAttributes);
        return result;
    }
}

/// <summary>One item kind's overrides (<c>Catalog:Kinds:{kind}</c>).</summary>
public sealed class CatalogKindOptions
{
    /// <summary>Field map overrides: a field left out (null) keeps the base mapping; <c>""</c> unmaps it.</summary>
    public CatalogFieldMapOverride FieldMap { get; set; } = new();

    public CatalogKindSplitOptions Split { get; set; } = new();

    /// <summary>Replaces <see cref="CatalogOptions.Ignore"/> when not empty.</summary>
    public List<string> Ignore { get; } = [];

    /// <summary>Replaces the embedding fields when <c>Fields</c> is not empty.</summary>
    public CatalogEmbeddingOptions Embedding { get; set; } = new();

    /// <summary>Replaces <see cref="CatalogOptions.FilterableAttributes"/> for this kind when not empty.</summary>
    public List<string> FilterableAttributes { get; } = [];
}

/// <summary>A kind's split overrides: <see cref="Separator"/> when set, <see cref="Fields"/> when not empty.</summary>
public sealed class CatalogKindSplitOptions
{
    public string? Separator { get; set; }

    public List<string> Fields { get; } = [];
}

/// <summary>
/// Per-field overrides of <see cref="CatalogFieldMap"/> for one item kind: null keeps the base value, an empty
/// string means "not mapped" for this kind, anything else is the source field or path.
/// </summary>
public sealed class CatalogFieldMapOverride
{
    public string? Id { get; set; }

    public string? Name { get; set; }

    public string? Description { get; set; }

    public string? Brand { get; set; }

    public string? Categories { get; set; }

    public string? Price { get; set; }

    public string? SalePrice { get; set; }

    public string? Currency { get; set; }

    public string? Url { get; set; }

    public string? Image { get; set; }

    public string? IsActive { get; set; }

    public string? InStock { get; set; }

    /// <summary>The base map with these overrides applied (the kind field itself is never overridden per kind).</summary>
    public CatalogFieldMap ApplyTo(CatalogFieldMap map)
    {
        ArgumentNullException.ThrowIfNull(map);
        return new CatalogFieldMap
        {
            Id = Pick(Id, map.Id),
            Name = Pick(Name, map.Name),
            Description = Pick(Description, map.Description),
            Brand = Pick(Brand, map.Brand),
            Categories = Pick(Categories, map.Categories),
            Price = Pick(Price, map.Price),
            SalePrice = Pick(SalePrice, map.SalePrice),
            Currency = Pick(Currency, map.Currency),
            Url = Pick(Url, map.Url),
            Image = Pick(Image, map.Image),
            IsActive = Pick(IsActive, map.IsActive),
            InStock = Pick(InStock, map.InStock),
            Kind = map.Kind,
        };
    }

    private static string? Pick(string? own, string? inherited) => own is null ? inherited : own.Length == 0 ? null : own;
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

    /// <summary>
    /// The field holding the item kind (<c>destination</c>, <c>hotel</c>), stored in lower case as <c>product.kind</c>
    /// (T3c.4). Not mapped by default: the kind then comes from the source or <see cref="CatalogOptions.DefaultKind"/>.
    /// </summary>
    public string? Kind { get; set; }
}

/// <summary>The <c>Catalog:Split</c> section.</summary>
public sealed class CatalogSplitOptions
{
    public string Separator { get; set; } = ",";

    /// <summary>Source field names (top-level) whose string values become arrays. Items are trimmed; empty items are dropped.</summary>
    public List<string> Fields { get; } = [];
}
