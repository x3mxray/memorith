using System.Text.Json;
using System.Text.Json.Nodes;

namespace Memorith.Connectors.Sitecore.ExperienceEdge;

/// <summary>
/// Turns one Experience Edge search result into a flat JSON record that <c>CatalogFieldMapper</c> can map like a JSON feed:
/// <list type="bullet">
/// <item><c>id</c> is the item id in <see cref="ExperienceEdgeOptions.IdFormat"/>; <c>name</c> and <c>path</c> become
/// <c>itemName</c> and <c>itemPath</c>; <c>url { path }</c> becomes the string <c>url</c>.</item>
/// <item>Each entry of <c>fields [{ name, jsonValue }]</c> becomes a property named after the field (camel-cased by
/// default). A field overrides the item metadata of the same name, except <c>id</c>.</item>
/// <item>Values are unwrapped: <c>{ "value": x }</c> and <c>{ "jsonValue": x }</c> → <c>x</c> (text, number, checkbox,
/// image <c>{ src, alt }</c>);
/// a linked item (an object with <c>id</c>, in a multilist array or a droplink) → its label (the
/// <see cref="ExperienceEdgeQuery.LinkLabelField"/>, else <c>displayName</c>, else <c>name</c>).</item>
/// <item>Any other top-level property (an alias in a custom query) is unwrapped the same way.</item>
/// </list>
/// </summary>
internal sealed class EdgeItemNormalizer
{
    private readonly bool _camelCase;
    private readonly string _idFormat;
    private readonly string? _linkLabelField;
    private readonly HashSet<string> _linkFields;

    public EdgeItemNormalizer(ExperienceEdgeOptions options, ExperienceEdgeQuery query)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(query);
        _camelCase = options.CamelCaseFieldNames;
        _idFormat = options.IdFormat;
        _linkLabelField = string.IsNullOrWhiteSpace(query.LinkLabelField) ? null : query.LinkLabelField.Trim();
        _linkFields = new HashSet<string>(
            query.Links.Where(l => !string.IsNullOrWhiteSpace(l.Field)).Select(l => l.Field!.Trim()),
            StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The normalized record and the ids linked from each configured link field (by the field's configured name).</summary>
    public (JsonObject Record, Dictionary<string, List<string>> Links) Normalize(JsonElement item)
    {
        var record = new JsonObject();
        var links = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (item.ValueKind != JsonValueKind.Object)
        {
            return (record, links);
        }

        JsonNode? id = null;
        foreach (var property in item.EnumerateObject())
        {
            switch (property.Name)
            {
                case "id":
                    id = property.Value.ValueKind == JsonValueKind.String ? JsonValue.Create(NormalizeId(property.Value.GetString()!)) : Copy(property.Value);
                    break;
                case "name":
                    record["itemName"] = Copy(property.Value);
                    break;
                case "path":
                    record["itemPath"] = Copy(property.Value);
                    break;
                case "url":
                    record["url"] = property.Value is { ValueKind: JsonValueKind.Object } url && url.TryGetProperty("path", out var path)
                        ? Copy(path)
                        : Unwrap(property.Value);
                    break;
                case "fields" when property.Value.ValueKind == JsonValueKind.Array:
                    // Read below, so fields override the metadata whatever the property order.
                    break;
                default:
                    record[FieldName(property.Name)] = Unwrap(property.Value);
                    break;
            }
        }

        if (item.TryGetProperty("fields", out var fields) && fields.ValueKind == JsonValueKind.Array)
        {
            foreach (var field in fields.EnumerateArray())
            {
                if (field.ValueKind != JsonValueKind.Object
                    || !field.TryGetProperty("name", out var nameElement)
                    || nameElement.GetString() is not { Length: > 0 } fieldName)
                {
                    continue;
                }

                var value = field.TryGetProperty("jsonValue", out var json) ? json
                    : field.TryGetProperty("value", out var plain) ? plain
                    : default;
                if (_linkFields.Contains(fieldName))
                {
                    links[fieldName] = LinkedIds(value);
                }

                var name = FieldName(fieldName);
                if (!string.Equals(name, "id", StringComparison.OrdinalIgnoreCase))
                {
                    record[name] = value.ValueKind == JsonValueKind.Undefined ? null : Unwrap(value);
                }
            }
        }

        if (id is not null)
        {
            record["id"] = id;
        }

        return (record, links);
    }

    /// <summary>A GUID in the configured format; any other id is kept as it is (trimmed).</summary>
    public string NormalizeId(string id) =>
        Guid.TryParse(id.Trim(), out var guid) ? guid.ToString(_idFormat, System.Globalization.CultureInfo.InvariantCulture).ToLowerInvariant() : id.Trim();

    private List<string> LinkedIds(JsonElement value)
    {
        var ids = new List<string>();
        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var element in value.EnumerateArray())
            {
                AddId(element);
            }
        }
        else
        {
            AddId(value);
        }

        return ids;

        void AddId(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty("id", out var id) && id.GetString() is { Length: > 0 } text)
            {
                ids.Add(NormalizeId(text));
            }
        }
    }

    private string FieldName(string name)
    {
        if (!_camelCase)
        {
            return name;
        }

        var compact = name.Replace(" ", string.Empty, StringComparison.Ordinal);
        return compact.Length == 0 ? name : JsonNamingPolicy.CamelCase.ConvertName(compact);
    }

    private JsonNode? Unwrap(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Array:
                var array = new JsonArray();
                foreach (var element in value.EnumerateArray())
                {
                    array.Add(Unwrap(element));
                }

                return array;
            case JsonValueKind.Object when IsLinkedItem(value):
                return LinkLabel(value);
            case JsonValueKind.Object when value.TryGetProperty("jsonValue", out var json):
                return Unwrap(json);
            case JsonValueKind.Object when value.TryGetProperty("value", out var inner):
                return Unwrap(inner);
            case JsonValueKind.Object:
                var obj = new JsonObject();
                foreach (var property in value.EnumerateObject())
                {
                    obj[property.Name] = Unwrap(property.Value);
                }

                return obj;
            default:
                return Copy(value);
        }
    }

    private static bool IsLinkedItem(JsonElement value) =>
        value.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
        && (value.TryGetProperty("name", out _) || value.TryGetProperty("displayName", out _) || value.TryGetProperty("fields", out _));

    private JsonNode? LinkLabel(JsonElement item)
    {
        if (_linkLabelField is not null
            && item.TryGetProperty("fields", out var fields)
            && fields.ValueKind == JsonValueKind.Object
            && TryGetIgnoringCase(fields, _linkLabelField, out var field)
            && Unwrap(field) is JsonValue label)
        {
            return label;
        }

        foreach (var name in (ReadOnlySpan<string>)["displayName", "name"])
        {
            if (item.TryGetProperty(name, out var text) && text.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(text.GetString()))
            {
                return JsonValue.Create(text.GetString());
            }
        }

        return JsonValue.Create(NormalizeId(item.GetProperty("id").GetString()!));
    }

    private static bool TryGetIgnoringCase(JsonElement obj, string name, out JsonElement value)
    {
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

    private static JsonNode? Copy(JsonElement value) => value.ValueKind == JsonValueKind.Null ? null : JsonNode.Parse(value.GetRawText());
}
