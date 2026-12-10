using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Memorith.Core.Catalog;

namespace Memorith.Infrastructure.Ask;

/// <summary>A catalog item as the Ask model sees it (<c>C{Number}</c>) and as a citation shows it.</summary>
/// <param name="Number">The item's number in the prompt, from 1.</param>
/// <param name="ItemId">The item's id (<c>product.sku</c>, the id the site uses).</param>
/// <param name="Kind">The item kind, or null.</param>
/// <param name="Title">The item's name, followed by its parent's name in parentheses when it belongs to one.</param>
/// <param name="Url">The item's page; the parent's page for a kind with a configured parent.</param>
/// <param name="Snippet">A short plain-text excerpt (the description, else the first field shown).</param>
public sealed record AskCatalogItem(int Number, string ItemId, string? Kind, string Title, string? Url, string Snippet);

/// <summary>The rendered catalog given to the Ask model.</summary>
/// <param name="Items">The items in the prompt, in number order (<c>Items[n - 1]</c> is <c>C{n}</c>).</param>
/// <param name="Text">The entries, one block per item, for the <c>&lt;catalog&gt;</c> message.</param>
/// <param name="Truncated">Whether items were left out (more than <c>Ask:MaxItems</c>, or over <c>Ask:MaxCatalogChars</c>).</param>
public sealed record AskCatalog(IReadOnlyList<AskCatalogItem> Items, string Text, bool Truncated);

/// <summary>
/// Renders the tenant's active catalog items for the Ask prompt (T4d.11). Pure: the caller loads the products (in a
/// stable order, so the rendered text, and with it the provider's prompt cache, stays the same while the catalog
/// doesn't change). Each item is an entry <c>C{n}. {kind}: {name}</c> followed by <c>field: value</c> lines, with the
/// configured fields of its kind (<see cref="AskOptions"/>), HTML removed and long values cut. An item of a kind with
/// a configured parent gets a <c>belongs to: C{m} {parent name}</c> line, its parent's name in its title and its
/// parent's page as its URL. Business-neutral: nothing here knows a kind or field name.
/// </summary>
public sealed partial class AskCatalogBuilder
{
    private static readonly string[] PromotedFirst = ["sku", "name", "brand", "description", "categories"];

    private readonly AskOptions _options;
    private readonly CatalogOptions _catalog;
    private readonly ProductEmbeddingText _embedding;
    private readonly Dictionary<string, IReadOnlyList<string>> _fields = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _lock = new();

    public AskCatalogBuilder(AskOptions options, CatalogOptions catalog)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(catalog);
        _options = options;
        _catalog = catalog;
        _embedding = new ProductEmbeddingText(catalog);
    }

    /// <summary>The fields shown for items of <paramref name="kind"/>, in order (without <c>name</c> and the parent attribute).</summary>
    public IReadOnlyList<string> FieldsFor(string? kind)
    {
        var key = kind ?? string.Empty;
        lock (_lock)
        {
            if (_fields.TryGetValue(key, out var cached))
            {
                return cached;
            }

            IEnumerable<string> fields;
            if (kind is not null && _options.Kinds.TryGetValue(kind, out var own) && own.Fields.Count > 0)
            {
                fields = own.Fields;
            }
            else if (_options.Fields.Count > 0)
            {
                fields = _options.Fields;
            }
            else
            {
                fields = _embedding.FieldsFor(kind).Concat(_catalog.ForKind(kind).FilterableAttributes).Append("price");
            }

            var parent = ParentAttribute(kind);
            IReadOnlyList<string> result =
            [
                .. fields
                    .Where(f => !string.IsNullOrWhiteSpace(f))
                    .Select(f => f.Trim())
                    .Where(f => !f.Equals("name", StringComparison.OrdinalIgnoreCase))
                    .Where(f => parent is null || !f.Equals(parent, StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase),
            ];
            _fields[key] = result;
            return result;
        }
    }

    /// <summary>
    /// Renders <paramref name="products"/> (the active items of the shown kinds, in catalog order, as
    /// <see cref="AskCatalogLoader"/> reads them) as numbered entries.
    /// </summary>
    public AskCatalog Build(IReadOnlyList<Product> products)
    {
        ArgumentNullException.ThrowIfNull(products);
        var shown = products.ToList();
        var truncated = shown.Count > _options.MaxItems;
        if (truncated)
        {
            shown = shown.Take(_options.MaxItems).ToList();
        }

        var bySku = new Dictionary<string, (int Number, Product Product)>(StringComparer.Ordinal);
        for (var i = 0; i < shown.Count; i++)
        {
            bySku.TryAdd(shown[i].Sku, (i + 1, shown[i]));
        }

        var items = new List<AskCatalogItem>(shown.Count);
        var text = new StringBuilder();
        for (var i = 0; i < shown.Count; i++)
        {
            var product = shown[i];
            var number = i + 1;
            var parent = ParentOf(product, bySku);
            var entry = Render(product, number, parent, out var firstValue);
            if (text.Length + entry.Length > _options.MaxCatalogChars)
            {
                truncated = true;
                break;
            }

            text.Append(entry);
            var name = Clean(product.Name) ?? product.Sku;
            var parentName = parent is { } p ? Clean(p.Product.Name) ?? p.Product.Sku : null;
            items.Add(new AskCatalogItem(
                number,
                product.Sku,
                product.Kind,
                parentName is null ? name : $"{name} ({parentName})",
                parent?.Product.Url ?? product.Url,
                Cut(Clean(product.Description) ?? firstValue ?? name, _options.SnippetLength)));
        }

        return new AskCatalog(items, text.ToString().TrimEnd('\n'), truncated);
    }

    /// <summary>
    /// Plain text from catalog content: entities decoded, HTML tags removed (block ends become <c>"; "</c>), prompt
    /// delimiters defused, whitespace collapsed. Null when nothing is left.
    /// </summary>
    internal static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var text = WebUtility.HtmlDecode(value);
        text = BlockEnd().Replace(text, "; ");
        text = Tag().Replace(text, " ");
        text = Delimiter().Replace(text, "[delimiter]");
        text = Whitespace().Replace(text, " ");
        text = RepeatedSeparator().Replace(text, "; ");
        text = text.Trim().Trim(';').Trim();
        return text.Length == 0 ? null : text;
    }

    /// <summary><paramref name="value"/> cut to <paramref name="max"/> characters at a word boundary, with an ellipsis.</summary>
    internal static string Cut(string value, int max)
    {
        if (value.Length <= max)
        {
            return value;
        }

        var cut = value[..(max - 1)];
        var space = cut.LastIndexOf(' ');
        if (space > max / 2)
        {
            cut = cut[..space];
        }

        return cut.TrimEnd(' ', ',', ';', '.') + "…";
    }

    private string? ParentAttribute(string? kind) =>
        kind is not null && _options.Kinds.TryGetValue(kind, out var own) && !string.IsNullOrWhiteSpace(own.Parent) ? own.Parent.Trim() : null;

    private (int Number, Product Product)? ParentOf(Product product, Dictionary<string, (int Number, Product Product)> bySku)
    {
        if (ParentAttribute(product.Kind) is not { } attribute)
        {
            return null;
        }

        using var attributes = JsonDocument.Parse(string.IsNullOrWhiteSpace(product.Attributes) ? "{}" : product.Attributes);
        if (Attribute(attributes.RootElement, attribute) is not { } value)
        {
            return null;
        }

        // A relation may hold several ids (an item linked from several parents): the first one known is the parent.
        IEnumerable<JsonElement> ids = value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [value];
        foreach (var id in ids)
        {
            if (id.ValueKind == JsonValueKind.String && id.GetString() is { } sku && bySku.TryGetValue(sku.Trim(), out var parent)
                && !ReferenceEquals(parent.Product, product))
            {
                return parent;
            }
        }

        return null;
    }

    private string Render(Product product, int number, (int Number, Product Product)? parent, out string? firstValue)
    {
        firstValue = null;
        var entry = new StringBuilder();
        entry.Append('C').Append(number.ToString(CultureInfo.InvariantCulture)).Append(". ");
        if (Clean(product.Kind) is { } kind)
        {
            entry.Append(kind).Append(": ");
        }

        entry.Append(Clean(product.Name) ?? product.Sku).Append('\n');
        if (parent is { } p)
        {
            entry.Append("belongs to: C").Append(p.Number.ToString(CultureInfo.InvariantCulture)).Append(' ')
                .Append(Clean(p.Product.Name) ?? p.Product.Sku).Append('\n');
        }

        using var attributes = JsonDocument.Parse(string.IsNullOrWhiteSpace(product.Attributes) ? "{}" : product.Attributes);
        foreach (var field in FieldsFor(product.Kind))
        {
            var value = Value(product, attributes.RootElement, field);
            if (value is null)
            {
                continue;
            }

            value = Cut(value, _options.MaxValueLength);
            firstValue ??= value;
            entry.Append(field).Append(": ").Append(value).Append('\n');
        }

        return entry.Append('\n').ToString();
    }

    /// <summary>
    /// A field's text: the promoted name, brand, description or categories (as for embeddings), else the attribute of
    /// that name, else the promoted price, sale price or currency. So a source's own display text (a <c>price</c>
    /// attribute such as "from $799") wins over the bare number.
    /// </summary>
    private static string? Value(Product product, JsonElement attributes, string field)
    {
        if (PromotedFirst.Contains(field, StringComparer.OrdinalIgnoreCase))
        {
            return field.ToUpperInvariant() switch
            {
                "SKU" => product.Sku,
                "NAME" => Clean(product.Name),
                "BRAND" => Clean(product.Brand),
                "DESCRIPTION" => Clean(product.Description),
                _ => product.Categories is { Length: > 0 } categories ? Clean(string.Join(", ", categories)) : null,
            };
        }

        if (Attribute(attributes, field) is { } attribute)
        {
            return Render(attribute);
        }

        return field.ToUpperInvariant() switch
        {
            "PRICE" => product.Price?.ToString(CultureInfo.InvariantCulture),
            "SALEPRICE" => product.SalePrice?.ToString(CultureInfo.InvariantCulture),
            "CURRENCY" => Clean(product.Currency),
            _ => null,
        };
    }

    private static JsonElement? Attribute(JsonElement attributes, string field)
    {
        if (attributes.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var property in attributes.EnumerateObject())
        {
            if (property.Name.Equals(field, StringComparison.OrdinalIgnoreCase))
            {
                return property.Value;
            }
        }

        return null;
    }

    private static string? Render(JsonElement value) =>
        value.ValueKind switch
        {
            JsonValueKind.String => Clean(value.GetString()),
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Array => Join(value.EnumerateArray().Select(Render).Where(v => v is not null).Cast<string>()),
            _ => null,
        };

    private static string? Join(IEnumerable<string> values)
    {
        var joined = string.Join(", ", values);
        return joined.Length == 0 ? null : joined;
    }

    [GeneratedRegex(@"</\s*(?:li|p|div|h[1-6]|tr|ul|ol)\s*>|<\s*br\s*/?\s*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex BlockEnd();

    [GeneratedRegex(@"<[^<>]*>", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Tag();

    // What is left of a prompt delimiter after the tags are gone (an unclosed "<catalog" or "</shopper_text").
    [GeneratedRegex(@"<\s*/?\s*(?:catalog|shopper_text)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Delimiter();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"(?:\s*;\s*){2,}", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex RepeatedSeparator();
}
