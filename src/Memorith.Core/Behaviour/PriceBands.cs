using System.Globalization;

namespace Memorith.Core.Behaviour;

/// <summary>
/// Maps a price to a band key using ascending upper bounds, e.g. bounds <c>[25, 50, 100]</c> give
/// <c>0-25</c>, <c>25-50</c>, <c>50-100</c> and <c>100+</c>. A price equal to a bound belongs to the band above it.
/// Prices are in the catalog currency; bands are not converted.
/// </summary>
public static class PriceBands
{
    public static string For(decimal price, IReadOnlyList<decimal> bounds)
    {
        ArgumentNullException.ThrowIfNull(bounds);
        if (price < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(price), price, "A price cannot be negative.");
        }

        var lower = 0m;
        foreach (var upper in bounds)
        {
            if (upper <= lower)
            {
                throw new ArgumentException("Price band bounds must be positive and strictly ascending.", nameof(bounds));
            }

            if (price < upper)
            {
                return $"{Format(lower)}-{Format(upper)}";
            }

            lower = upper;
        }

        return $"{Format(lower)}+";
    }

    private static string Format(decimal value) => value.ToString("0.##", CultureInfo.InvariantCulture);
}
