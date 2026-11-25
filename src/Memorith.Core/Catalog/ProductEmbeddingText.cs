using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Memorith.Core.Catalog;

/// <summary>
/// Builds the text a product is embedded from, using the fields in <c>Catalog:Embedding:Fields</c>
/// (ADR-0014; default: name, brand, categories, description). Each field is a promoted field or an attribute
/// (source name, case-insensitive). The name comes first as a plain line if listed first; every other field is
/// a <c>field: value</c> line. Arrays are joined with <c>", "</c>; missing, empty and object values are skipped.
/// </summary>
/// <remarks>
/// The text, and so <see cref="Hash"/>, changes only when a listed field changes, so a price or stock change
/// never re-embeds a product.
/// </remarks>
public sealed class ProductEmbeddingText
{
    /// <summary>
    /// Longest text sent to the model, in characters. Well under the 8,191-token input limit of current
    /// embedding models; product texts are normally a few hundred characters.
    /// </summary>
    public const int MaxLength = 8000;

    private readonly IReadOnlyList<string> _fields;
    private readonly Dictionary<string, IReadOnlyList<string>> _byKind = new(StringComparer.Ordinal);

    public ProductEmbeddingText(CatalogOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _fields = Clean(options.Embedding.EffectiveFields);
        foreach (var (kind, overrides) in options.Kinds)
        {
            if (CatalogFieldMapper.NormalizeKind(kind) is { } name && overrides.Embedding.Fields.Count > 0)
            {
                _byKind[name] = Clean(overrides.Embedding.Fields);
            }
        }
    }

    /// <summary>The configured fields, in order (items whose kind has its own fields use <see cref="FieldsFor"/>).</summary>
    public IReadOnlyList<string> Fields => _fields;

    /// <summary>The fields for an item of <paramref name="kind"/>: the kind's own (<c>Catalog:Kinds:{kind}:Embedding</c>), else <see cref="Fields"/>.</summary>
    public IReadOnlyList<string> FieldsFor(string? kind) =>
        CatalogFieldMapper.NormalizeKind(kind) is { } name && _byKind.TryGetValue(name, out var fields) ? fields : _fields;

    /// <summary>The embedding text of <paramref name="product"/>; empty when none of the fields has a value.</summary>
    public string Build(Product product)
    {
        ArgumentNullException.ThrowIfNull(product);

        using var attributes = JsonDocument.Parse(string.IsNullOrWhiteSpace(product.Attributes) ? "{}" : product.Attributes);
        var text = new StringBuilder();
        foreach (var field in FieldsFor(product.Kind))
        {
            var value = Promoted(product, field, out var isPromoted);
            if (!isPromoted)
            {
                value = Attribute(attributes.RootElement, field);
            }

            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            if (text.Length > 0)
            {
                text.Append('\n');
            }

            if (text.Length == 0 && field.Equals("name", StringComparison.OrdinalIgnoreCase))
            {
                text.Append(value);
            }
            else
            {
                text.Append(field).Append(": ").Append(value);
            }
        }

        return text.Length <= MaxLength ? text.ToString() : text.ToString(0, MaxLength);
    }

    /// <summary>SHA-256 (lowercase hex) of an embedding text, stored as <c>product_embedding.text_hash</c>.</summary>
    public static string Hash(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    private static string? Promoted(Product product, string field, out bool isPromoted)
    {
        isPromoted = true;
        switch (field.ToUpperInvariant())
        {
            case "SKU":
                return product.Sku;
            case "NAME":
                return product.Name;
            case "BRAND":
                return product.Brand;
            case "DESCRIPTION":
                return product.Description;
            case "CATEGORIES":
                return product.Categories is { Length: > 0 } categories ? string.Join(", ", categories) : null;
            default:
                isPromoted = false;
                return null;
        }
    }

    private static string? Attribute(JsonElement attributes, string field)
    {
        if (attributes.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var property in attributes.EnumerateObject())
        {
            if (property.Name.Equals(field, StringComparison.OrdinalIgnoreCase))
            {
                return Render(property.Value);
            }
        }

        return null;
    }

    private static string? Render(JsonElement value) =>
        value.ValueKind switch
        {
            JsonValueKind.String => value.GetString()?.Trim(),
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
            JsonValueKind.Array => string.Join(", ", value.EnumerateArray().Select(Render).Where(v => !string.IsNullOrWhiteSpace(v))),
            _ => null,
        };

    private static List<string> Clean(IEnumerable<string> fields) =>
        [.. fields.Where(f => !string.IsNullOrWhiteSpace(f)).Select(f => f.Trim())];
}
