using System.Globalization;
using System.Text.Json;
using Memorith.Core.Guests;

namespace Memorith.Infrastructure.Ingestion;

/// <summary>
/// What the Ingestion Worker reads from a stored <c>signal.payload</c>
/// (<c>{"data":{...},"text":"...","sessionId":"...","identifiers":[{"provider":"...","id":"..."}]}</c>,
/// architecture §6.3). Intake already named and hashed the identifiers (ADR-0019), so no configuration is needed
/// here. Only
/// structured fields are read here; <c>text</c> is never parsed and never leaves the database for an LLM
/// from this worker.
/// </summary>
internal sealed record SignalPayload(
    string? SessionId,
    IReadOnlyList<(IdentityKind Kind, string Value)> Identities,
    IReadOnlyList<ProductRef> Products,
    IReadOnlyList<string> Brands,
    IReadOnlyList<string> Categories)
{
    /// <summary>Payload member with the event's identities: <c>[{"provider","id"}]</c>, ids in their stored form.</summary>
    public const string IdentifiersMember = "identifiers";

    private const int MaxItems = 100;
    private const int MaxIdentifiers = 20;

    public static SignalPayload Parse(string payload)
    {
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        var identities = new List<(IdentityKind, string)>();
        var products = new List<ProductRef>();
        var brands = new List<string>();
        var categories = new List<string>();

        var sessionId = String(root, "sessionId");
        if (Array(root, IdentifiersMember) is { } identifiers)
        {
            foreach (var identifier in identifiers.EnumerateArray().Take(MaxIdentifiers))
            {
                if (identifier.ValueKind == JsonValueKind.Object
                    && String(identifier, "provider") is { } provider && IdentityKind.IsValidName(provider)
                    && String(identifier, "id") is { } id)
                {
                    var kind = new IdentityKind(provider);
                    if (!kind.IsBuiltIn && !identities.Contains((kind, id)))
                    {
                        identities.Add((kind, id));
                    }
                }
            }
        }

        if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
        {
            // An order or cart lists its lines; a view or add names one product.
            var lines = Array(data, "items") ?? Array(data, "lines") ?? Array(data, "products");
            if (lines is { } list)
            {
                foreach (var line in list.EnumerateArray().Take(MaxItems))
                {
                    if (line.ValueKind == JsonValueKind.Object && ProductRef.From(line) is { } item)
                    {
                        products.Add(item);
                    }
                }
            }
            else if (ProductRef.From(data) is { } product)
            {
                products.Add(product);
            }
            else
            {
                // A search or category page: no product, but maybe a brand or category filter.
                if (String(data, "brand") is { } brand)
                {
                    brands.Add(brand);
                }

                categories.AddRange(ProductRef.CategoriesOf(data));
            }
        }

        return new SignalPayload(sessionId, identities, products, brands, categories);
    }

    internal static string? String(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            && value.GetString() is { } text && !string.IsNullOrWhiteSpace(text)
            ? text.Trim()
            : null;

    private static JsonElement? Array(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array ? value : null;
}

/// <summary>A product named by a signal, with any attributes the signal itself carries.</summary>
internal sealed record ProductRef(string Sku, string? Brand, IReadOnlyList<string> Categories, decimal? Price)
{
    public static ProductRef? From(JsonElement element)
    {
        var sku = SignalPayload.String(element, "productId") ?? SignalPayload.String(element, "sku");
        if (sku is null)
        {
            return null;
        }

        return new ProductRef(sku, SignalPayload.String(element, "brand"), CategoriesOf(element), PriceOf(element));
    }

    internal static List<string> CategoriesOf(JsonElement element)
    {
        var result = new List<string>();
        if (SignalPayload.String(element, "category") is { } category)
        {
            result.Add(category);
        }

        if (element.TryGetProperty("categories", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            result.AddRange(list.EnumerateArray()
                .Where(c => c.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(c.GetString()))
                .Select(c => c.GetString()!.Trim())
                .Take(20));
        }

        return result;
    }

    private static decimal? PriceOf(JsonElement element)
    {
        if (!element.TryGetProperty("price", out var price))
        {
            return null;
        }

        return price.ValueKind switch
        {
            JsonValueKind.Number when price.TryGetDecimal(out var number) && number >= 0 => number,
            JsonValueKind.String when decimal.TryParse(price.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0 => parsed,
            _ => null,
        };
    }
}
