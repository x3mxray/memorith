using System.Globalization;

namespace Memorith.Core.Recommendations;

/// <summary>
/// Matches a field/value pair (exclusions, affinities, boost rules) against a product. Values compare whole, trimmed
/// and case-insensitively, except SKUs, which compare exactly.
/// </summary>
public static class ProductMatcher
{
    /// <summary>True for <c>brand</c>, <c>category</c> (or <c>categories</c>), <c>sku</c> and <c>priceBand</c>.</summary>
    public static bool IsPromotedField(string field) =>
        Is(field, ProductFields.Brand) || Is(field, ProductFields.Category) || Is(field, "categories")
        || Is(field, ProductFields.Sku) || Is(field, ProductFields.PriceBand);

    /// <summary>
    /// The product's own spelling of the matched value (for explanations), or null when the product does not match.
    /// Any field that is not promoted is looked up as an attribute.
    /// </summary>
    public static string? Match(ProductSnapshot product, string field, string value)
    {
        ArgumentNullException.ThrowIfNull(product);
        var wanted = value.AsSpan().Trim();
        if (wanted.IsEmpty)
        {
            return null;
        }

        if (Is(field, ProductFields.Brand))
        {
            return product.Brand is { } brand && Same(brand, wanted) ? brand.Trim() : null;
        }

        if (Is(field, ProductFields.Category) || Is(field, "categories"))
        {
            return FirstSame(product.Categories, wanted);
        }

        if (Is(field, ProductFields.Sku))
        {
            return wanted.SequenceEqual(product.Sku) ? product.Sku : null;
        }

        if (Is(field, ProductFields.PriceBand))
        {
            return product.EffectivePrice is { } price && InPriceBand(price, wanted) ? wanted.ToString() : null;
        }

        return FirstSame(product.AttributeValues(field), wanted);
    }

    /// <summary>
    /// Whether <paramref name="price"/> falls in a band key as written by <c>PriceBands.For</c>: <c>25-50</c> means
    /// 25 ≤ price &lt; 50, <c>250+</c> means price ≥ 250. A key that does not parse never matches.
    /// </summary>
    public static bool InPriceBand(decimal price, ReadOnlySpan<char> band)
    {
        band = band.Trim();
        if (band.EndsWith("+"))
        {
            return TryParse(band[..^1], out var floor) && price >= floor;
        }

        var dash = band.IndexOf('-');
        return dash > 0
            && TryParse(band[..dash], out var lower)
            && TryParse(band[(dash + 1)..], out var upper)
            && price >= lower && price < upper;
    }

    internal static bool Same(string candidate, ReadOnlySpan<char> wanted) =>
        candidate.AsSpan().Trim().Equals(wanted, StringComparison.OrdinalIgnoreCase);

    private static string? FirstSame(IReadOnlyList<string> values, ReadOnlySpan<char> wanted)
    {
        for (var i = 0; i < values.Count; i++)
        {
            if (Same(values[i], wanted))
            {
                return values[i].Trim();
            }
        }

        return null;
    }

    private static bool Is(string field, string name) => string.Equals(field, name, StringComparison.OrdinalIgnoreCase);

    private static bool TryParse(ReadOnlySpan<char> text, out decimal value) =>
        decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out value);
}
