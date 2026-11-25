using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Memorith.Core.Catalog;

/// <summary>The outcome of mapping one raw record: a product, or the reasons the record was skipped.</summary>
public sealed record CatalogMapResult(string Location, string? Sku, ProductData? Product, IReadOnlyList<string> Errors)
{
    public bool IsSuccess => Product is not null;
}

/// <summary>
/// Turns any JSON object into <see cref="ProductData"/> using the declarative map in <see cref="CatalogOptions"/>
/// (ADR-0014). Only the identifier is required. Promoted fields are coerced to their types (numbers and booleans
/// may arrive as strings); a value that cannot be coerced makes the record fail. Every other top-level field goes
/// to <c>attributes</c> under its source name, without nulls or empty strings; fields listed in
/// <c>Split</c> become string arrays. The content hash is SHA-256 over canonical JSON (sorted keys, normalized
/// numbers), so it does not depend on field order or number formatting in the source.
/// </summary>
public sealed class CatalogFieldMapper
{
    /// <summary>Longest SKU accepted (the column is <c>varchar(256)</c>).</summary>
    public const int MaxSkuLength = 256;

    /// <summary>Longest item kind accepted (the column is <c>varchar(64)</c>).</summary>
    public const int MaxKindLength = 64;

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        // Attributes are stored in jsonb and never rendered as HTML; keep non-ASCII text (e.g. Arabic) readable.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly FieldPath _id;
    private readonly FieldPath? _name;
    private readonly FieldPath? _description;
    private readonly FieldPath? _brand;
    private readonly FieldPath? _categories;
    private readonly FieldPath? _price;
    private readonly FieldPath? _salePrice;
    private readonly FieldPath? _currency;
    private readonly FieldPath? _url;
    private readonly FieldPath? _image;
    private readonly FieldPath? _isActive;
    private readonly FieldPath? _inStock;
    private readonly FieldPath? _kind;
    private readonly string? _defaultKind;

    /// <summary>A mapper per configured item kind (<see cref="CatalogOptions.ForKind"/>); empty without kinds.</summary>
    private readonly Dictionary<string, CatalogFieldMapper> _byKind = new(StringComparer.Ordinal);

    private readonly HashSet<string> _promotedTopLevel = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _split;
    private readonly HashSet<string> _ignore;
    private readonly string _separator;

    public CatalogFieldMapper(CatalogOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var map = options.FieldMap ?? throw new ArgumentException("Catalog:FieldMap is missing.", nameof(options));

        _id = FieldPath.Parse(map.Id)
            ?? throw new ArgumentException("Catalog:FieldMap:Id is required: it names the product identifier field.", nameof(options));
        _name = FieldPath.Parse(map.Name);
        _description = FieldPath.Parse(map.Description);
        _brand = FieldPath.Parse(map.Brand);
        _categories = FieldPath.Parse(map.Categories);
        _price = FieldPath.Parse(map.Price);
        _salePrice = FieldPath.Parse(map.SalePrice);
        _currency = FieldPath.Parse(map.Currency);
        _url = FieldPath.Parse(map.Url);
        _image = FieldPath.Parse(map.Image);
        _isActive = FieldPath.Parse(map.IsActive);
        _inStock = FieldPath.Parse(map.InStock);
        _kind = FieldPath.Parse(map.Kind);
        _defaultKind = NormalizeKind(options.DefaultKind);

        _ignore = new HashSet<string>(Clean(options.Ignore), StringComparer.OrdinalIgnoreCase);
        _split = new HashSet<string>(Clean(options.Split?.Fields ?? []), StringComparer.OrdinalIgnoreCase);
        _separator = string.IsNullOrEmpty(options.Split?.Separator) ? "," : options.Split.Separator;

        foreach (var kind in options.Kinds.Keys)
        {
            if (NormalizeKind(kind) is { } name)
            {
                // ForKind returns options without kinds of their own, so this never recurses further.
                _byKind[name] = new CatalogFieldMapper(options.ForKind(kind));
            }
        }

        FieldPath?[] promoted = [_id, _name, _description, _brand, _categories, _price, _salePrice, _currency, _url, _image, _isActive, _inStock, _kind];
        foreach (var path in promoted)
        {
            // Only a top-level mapping consumes its source field; a nested path leaves the parent object in attributes.
            if (path is { IsTopLevel: true })
            {
                if (_ignore.Contains(path.Segments[0]))
                {
                    throw new ArgumentException(
                        $"Catalog field '{path}' is both mapped in Catalog:FieldMap and listed in Catalog:Ignore.", nameof(options));
                }

                _promotedTopLevel.Add(path.Segments[0]);
            }
        }
    }

    /// <summary>Maps every record of <paramref name="source"/>. Read errors and mapping errors are results, not exceptions.</summary>
    public async IAsyncEnumerable<CatalogMapResult> MapAsync(
        ICatalogSource source,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        await foreach (var record in source.ReadAsync(cancellationToken).WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            yield return Map(record);
        }
    }

    public CatalogMapResult Map(CatalogRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return record.Value is { } value
            ? Map(value, record.Location, record.Kind)
            : new CatalogMapResult(record.Location, null, null, [record.Error ?? "unreadable record"]);
    }

    public CatalogMapResult Map(JsonElement record, string location = "") => Map(record, location, sourceKind: null);

    /// <summary>
    /// Finds the item kind (the record's kind field, else <paramref name="sourceKind"/>, else
    /// <see cref="CatalogOptions.DefaultKind"/>), then maps with that kind's options when it has any.
    /// </summary>
    private CatalogMapResult Map(JsonElement record, string location, string? sourceKind)
    {
        if (record.ValueKind != JsonValueKind.Object)
        {
            return new CatalogMapResult(location, null, null, [$"record is a JSON {Kind(record)}, not an object"]);
        }

        var errors = new List<string>();
        var kind = NormalizeKind(ReadString(record, _kind, errors)) ?? NormalizeKind(sourceKind) ?? _defaultKind;
        if (kind is { Length: > MaxKindLength })
        {
            errors.Add($"{_kind?.ToString() ?? "kind"}: item kind is longer than {MaxKindLength} characters");
        }

        var mapper = kind is not null && _byKind.TryGetValue(kind, out var forKind) ? forKind : this;
        return mapper.MapAs(record, location, kind, errors);
    }

    private CatalogMapResult MapAs(JsonElement record, string location, string? kind, List<string> errors)
    {
        var sku = ReadId(record, errors);
        var product = new ProductData
        {
            Sku = sku ?? string.Empty,
            Name = ReadString(record, _name, errors),
            Description = ReadString(record, _description, errors),
            Brand = ReadString(record, _brand, errors),
            Categories = ReadStringList(record, _categories, errors),
            Price = ReadDecimal(record, _price, errors),
            SalePrice = ReadDecimal(record, _salePrice, errors),
            Currency = ReadString(record, _currency, errors),
            Url = ReadString(record, _url, errors),
            ImageUrl = ReadString(record, _image, errors),
            IsActive = ReadBool(record, _isActive, errors),
            InStock = ReadBool(record, _inStock, errors),
            Kind = kind,
            ContentHash = string.Empty,
        };

        if (errors.Count > 0 || sku is null)
        {
            return new CatalogMapResult(location, sku, null, errors);
        }

        var attributes = BuildAttributes(record);
        product = product with
        {
            Attributes = ToCanonicalJson(attributes),
            ContentHash = ComputeHash(product, attributes),
        };
        return new CatalogMapResult(location, sku, product, []);
    }

    private string? ReadId(JsonElement record, List<string> errors)
    {
        if (_id.Resolve(record) is not { } value || IsEmpty(value))
        {
            errors.Add($"{_id}: required product identifier is missing or empty");
            return null;
        }

        var sku = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString()!.Trim(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };

        if (sku is null)
        {
            errors.Add($"{_id}: product identifier must be a string or a number, not a JSON {Kind(value)}");
            return null;
        }

        if (sku.Length > MaxSkuLength)
        {
            errors.Add($"{_id}: product identifier is longer than {MaxSkuLength} characters");
            return null;
        }

        return sku;
    }

    private static string? ReadString(JsonElement record, FieldPath? path, List<string> errors)
    {
        if (path?.Resolve(record) is not { } value || IsEmpty(value))
        {
            return null;
        }

        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                return value.GetString()!.Trim();
            case JsonValueKind.Number:
                return value.GetRawText();
            case JsonValueKind.True:
            case JsonValueKind.False:
                return value.GetBoolean() ? "true" : "false";
            default:
                errors.Add($"{path}: expected a string, got a JSON {Kind(value)}");
                return null;
        }
    }

    private List<string>? ReadStringList(JsonElement record, FieldPath? path, List<string> errors)
    {
        if (path?.Resolve(record) is not { } value || IsEmpty(value))
        {
            return null;
        }

        var items = new List<string>();
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                var text = value.GetString()!;
                if (path.IsTopLevel && _split.Contains(path.Segments[0]))
                {
                    items.AddRange(SplitValue(text));
                }
                else
                {
                    items.Add(text.Trim());
                }

                break;
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                {
                    if (IsEmpty(item))
                    {
                        continue;
                    }

                    if (item.ValueKind is not (JsonValueKind.String or JsonValueKind.Number))
                    {
                        errors.Add($"{path}: array items must be strings, got a JSON {Kind(item)}");
                        return null;
                    }

                    items.Add(item.ValueKind == JsonValueKind.String ? item.GetString()!.Trim() : item.GetRawText());
                }

                break;
            default:
                errors.Add($"{path}: expected a string or an array of strings, got a JSON {Kind(value)}");
                return null;
        }

        return items.Count > 0 ? items : null;
    }

    private static decimal? ReadDecimal(JsonElement record, FieldPath? path, List<string> errors)
    {
        if (path?.Resolve(record) is not { } value || IsEmpty(value))
        {
            return null;
        }

        decimal number;
        if (value.ValueKind == JsonValueKind.Number)
        {
            if (!value.TryGetDecimal(out number))
            {
                errors.Add($"{path}: number {value.GetRawText()} is out of range");
                return null;
            }
        }
        else if (value.ValueKind != JsonValueKind.String
            || !decimal.TryParse(value.GetString()!.Trim(), NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out number))
        {
            errors.Add($"{path}: expected a number, got {Describe(value)}");
            return null;
        }

        if (number < 0)
        {
            errors.Add($"{path}: must not be negative ({number.ToString(CultureInfo.InvariantCulture)})");
            return null;
        }

        return NormalizeDecimal(number);
    }

    private static bool? ReadBool(JsonElement record, FieldPath? path, List<string> errors)
    {
        if (path?.Resolve(record) is not { } value || IsEmpty(value))
        {
            return null;
        }

        switch (value.ValueKind)
        {
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            case JsonValueKind.Number when value.TryGetInt32(out var n) && n is 0 or 1:
                return n == 1;
            case JsonValueKind.String:
                switch (value.GetString()!.Trim().ToUpperInvariant())
                {
                    case "TRUE" or "YES" or "Y" or "1":
                        return true;
                    case "FALSE" or "NO" or "N" or "0":
                        return false;
                }

                break;
        }

        errors.Add($"{path}: expected a boolean, got {Describe(value)}");
        return null;
    }

    private JsonObject BuildAttributes(JsonElement record)
    {
        var attributes = new JsonObject();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in record.EnumerateObject())
        {
            // Duplicate names (in any casing) keep the first occurrence, like the promoted-field lookup.
            if (!seen.Add(property.Name) || _promotedTopLevel.Contains(property.Name) || _ignore.Contains(property.Name))
            {
                continue;
            }

            var node = _split.Contains(property.Name) && property.Value.ValueKind == JsonValueKind.String
                ? ToArrayNode(SplitValue(property.Value.GetString()!))
                : Normalize(property.Value);

            if (node is not null)
            {
                attributes[property.Name] = node;
            }
        }

        return attributes;
    }

    private IEnumerable<string> SplitValue(string text) =>
        text.Split(_separator, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private static JsonArray? ToArrayNode(IEnumerable<string> items)
    {
        var array = new JsonArray();
        foreach (var item in items)
        {
            array.Add(JsonValue.Create(item));
        }

        return array.Count > 0 ? array : null;
    }

    /// <summary>Copies a source value without nulls, empty strings, empty arrays or empty objects; strings are trimmed.</summary>
    private static JsonNode? Normalize(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                var text = value.GetString()!.Trim();
                return text.Length == 0 ? null : JsonValue.Create(text);
            case JsonValueKind.Number:
                return value.TryGetDecimal(out var number)
                    ? JsonValue.Create(NormalizeDecimal(number))
                    : JsonValue.Create(value.Clone());
            case JsonValueKind.True:
            case JsonValueKind.False:
                return JsonValue.Create(value.GetBoolean());
            case JsonValueKind.Array:
                var array = new JsonArray();
                foreach (var item in value.EnumerateArray())
                {
                    if (Normalize(item) is { } node)
                    {
                        array.Add(node);
                    }
                }

                return array.Count > 0 ? array : null;
            case JsonValueKind.Object:
                var obj = new JsonObject();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var property in value.EnumerateObject())
                {
                    if (seen.Add(property.Name) && Normalize(property.Value) is { } node)
                    {
                        obj[property.Name] = node;
                    }
                }

                return obj.Count > 0 ? obj : null;
            default:
                return null;
        }
    }

    private static string ComputeHash(ProductData product, JsonObject attributes)
    {
        var canonical = new JsonObject { ["sku"] = product.Sku };
        Add(canonical, "name", product.Name);
        Add(canonical, "description", product.Description);
        Add(canonical, "brand", product.Brand);
        if (product.Categories is { } categories)
        {
            canonical["categories"] = ToArrayNode(categories);
        }

        Add(canonical, "price", product.Price);
        Add(canonical, "salePrice", product.SalePrice);
        Add(canonical, "currency", product.Currency);
        Add(canonical, "url", product.Url);
        Add(canonical, "imageUrl", product.ImageUrl);
        Add(canonical, "isActive", product.IsActive);
        Add(canonical, "inStock", product.InStock);

        // Only when set, so a catalog without kinds keeps the hashes it had before item kinds existed.
        Add(canonical, "kind", product.Kind);
        canonical["attributes"] = attributes.DeepClone();

        var bytes = Encoding.UTF8.GetBytes(ToCanonicalJson(canonical));
        return Convert.ToHexStringLower(SHA256.HashData(bytes));

        static void Add<T>(JsonObject target, string name, T? value)
        {
            if (value is not null)
            {
                target[name] = JsonValue.Create(value);
            }
        }
    }

    /// <summary>JSON with object keys sorted ordinally at every level and no insignificant whitespace.</summary>
    internal static string ToCanonicalJson(JsonNode node)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            WriteCanonical(writer, node);
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonNode? node)
    {
        switch (node)
        {
            case null:
                writer.WriteNullValue();
                break;
            case JsonObject obj:
                writer.WriteStartObject();
                foreach (var (key, value) in obj.OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(key);
                    WriteCanonical(writer, value);
                }

                writer.WriteEndObject();
                break;
            case JsonArray array:
                writer.WriteStartArray();
                foreach (var item in array)
                {
                    WriteCanonical(writer, item);
                }

                writer.WriteEndArray();
                break;
            default:
                node.WriteTo(writer);
                break;
        }
    }

    /// <summary>Drops trailing zeros (85.0 → 85) so the hash ignores number formatting.</summary>
    internal static decimal NormalizeDecimal(decimal value) => value / 1.0000000000000000000000000000m;

    private static bool IsEmpty(JsonElement value) =>
        value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
        || (value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(value.GetString()));

    private static string Kind(JsonElement value) => value.ValueKind.ToString().ToLowerInvariant();

    private static string Describe(JsonElement value) => value.ValueKind == JsonValueKind.String
        ? $"\"{Truncate(value.GetString()!)}\""
        : $"a JSON {Kind(value)}";

    private static string Truncate(string text) => text.Length <= 40 ? text : text[..40] + "...";

    /// <summary>An item kind as stored: trimmed, lower case; null when empty.</summary>
    public static string? NormalizeKind(string? kind) =>
        string.IsNullOrWhiteSpace(kind) ? null : kind.Trim().ToLowerInvariant();

    private static IEnumerable<string> Clean(IEnumerable<string> names) =>
        names.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim());

    /// <summary>A source field: a top-level name or a dotted path into nested objects.</summary>
    private sealed class FieldPath
    {
        private readonly string _text;

        private FieldPath(string text, string[] segments)
        {
            _text = text;
            Segments = segments;
        }

        public string[] Segments { get; }

        public bool IsTopLevel => Segments.Length == 1;

        public static FieldPath? Parse(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            var trimmed = text.Trim();
            var path = trimmed.StartsWith("$.", StringComparison.Ordinal) ? trimmed[2..] : trimmed;
            var segments = path.Split('.', StringSplitOptions.TrimEntries);
            if (segments.Any(s => s.Length == 0))
            {
                throw new ArgumentException($"Catalog field path '{text}' has an empty segment.", nameof(text));
            }

            return new FieldPath(trimmed, segments);
        }

        /// <summary>The value at this path (property names matched case-insensitively), or null if absent.</summary>
        public JsonElement? Resolve(JsonElement record)
        {
            var current = record;
            foreach (var segment in Segments)
            {
                if (current.ValueKind != JsonValueKind.Object || !TryGetProperty(current, segment, out current))
                {
                    return null;
                }
            }

            return current;
        }

        public override string ToString() => _text;

        private static bool TryGetProperty(JsonElement obj, string name, out JsonElement value)
        {
            if (obj.TryGetProperty(name, out value))
            {
                return true;
            }

            foreach (var property in obj.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }

            value = default;
            return false;
        }
    }
}
