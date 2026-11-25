using System.Text.Json;
using Memorith.Core.Catalog;

namespace Memorith.Core.Recommendations;

/// <summary>
/// The engine's read-only view of a product (ADR-0014): the promoted fields plus the scalar attributes as
/// strings, keyed case-insensitively. Candidate providers build it from the <c>product</c> row
/// (<see cref="From(Product)"/>) or from a projection of it.
/// </summary>
public sealed record ProductSnapshot
{
    private readonly IReadOnlyDictionary<string, IReadOnlyList<string>> _attributes = Empty;

    private static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> Empty =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);

    public required Guid Id { get; init; }

    public required Guid TenantId { get; init; }

    public required string Sku { get; init; }

    public string? Name { get; init; }

    public string? Brand { get; init; }

    public IReadOnlyList<string> Categories { get; init; } = [];

    public decimal? Price { get; init; }

    public decimal? SalePrice { get; init; }

    public string? Currency { get; init; }

    public string? Url { get; init; }

    public string? ImageUrl { get; init; }

    /// <summary>Null means unknown (recommendable).</summary>
    public bool? IsActive { get; init; }

    /// <summary>Null means unknown, which counts as available.</summary>
    public bool? InStock { get; init; }

    /// <summary>Set when a full sync found the product missing from its source; never recommended.</summary>
    public DateTimeOffset? RemovedAt { get; init; }

    /// <summary>When the product became available, for the recency factor; null gives no recency score.</summary>
    public DateTimeOffset? PublishedAt { get; init; }

    /// <summary>The item kind (<c>product.kind</c>, T3c.4); null when the catalog has no kinds.</summary>
    public string? Kind { get; init; }

    /// <summary>
    /// Scalar attributes (strings, numbers, booleans and arrays of them) as string lists, keyed case-insensitively
    /// by source name. Nested objects are not included.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Attributes
    {
        get => _attributes;
        init => _attributes = value is Dictionary<string, IReadOnlyList<string>> d && ReferenceEquals(d.Comparer, StringComparer.OrdinalIgnoreCase)
            ? d
            : new Dictionary<string, IReadOnlyList<string>>(value, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The price the guest pays: the sale price when there is one, otherwise the list price.</summary>
    public decimal? EffectivePrice => SalePrice ?? Price;

    /// <summary>The display name for explanations: the name, or the SKU when the name is unknown.</summary>
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Sku : Name;

    /// <summary>Builds a snapshot of a product row; <see cref="PublishedAt"/> is the row's creation time.</summary>
    public static ProductSnapshot From(Product product)
    {
        ArgumentNullException.ThrowIfNull(product);
        return new ProductSnapshot
        {
            Id = product.Id,
            TenantId = product.TenantId,
            Sku = product.Sku,
            Name = product.Name,
            Brand = product.Brand,
            Categories = product.Categories ?? [],
            Price = product.Price,
            SalePrice = product.SalePrice,
            Currency = product.Currency,
            Url = product.Url,
            ImageUrl = product.ImageUrl,
            IsActive = product.IsActive,
            InStock = product.InStock,
            RemovedAt = product.RemovedAt,
            PublishedAt = product.CreatedAt,
            Kind = product.Kind,
            Attributes = ParseAttributes(product.Attributes),
        };
    }

    /// <summary>Parses an <c>attributes</c> JSON object into scalar string lists (see <see cref="Attributes"/>).</summary>
    public static Dictionary<string, IReadOnlyList<string>> ParseAttributes(string? json)
    {
        var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(json))
        {
            return result;
        }

        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            return result;
        }

        foreach (var property in document.RootElement.EnumerateObject())
        {
            List<string> values = [];
            if (property.Value.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in property.Value.EnumerateArray())
                {
                    AddScalar(item, values);
                }
            }
            else
            {
                AddScalar(property.Value, values);
            }

            if (values.Count > 0)
            {
                result[property.Name] = values;
            }
        }

        return result;
    }

    /// <summary>The values of an attribute, or an empty list.</summary>
    public IReadOnlyList<string> AttributeValues(string name) =>
        _attributes.TryGetValue(name, out var values) ? values : [];

    private static void AddScalar(JsonElement element, List<string> values)
    {
        var text = element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number => element.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null,
        };

        if (!string.IsNullOrWhiteSpace(text))
        {
            values.Add(text.Trim());
        }
    }
}
