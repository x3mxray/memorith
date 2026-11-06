using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Memorith.Core.Recommendations;

/// <summary>
/// Reads a budget fact's value into a <see cref="Budget"/>. Understands the short strings the Extraction prompt asks
/// for (<c>under 100 eur</c>, <c>50-100</c>, <c>between 50 and 100 usd</c>, <c>at least 30</c>, <c>£200</c>) and
/// structured values written through the Memory API (<c>{"min": 50, "max": 100, "currency": "EUR"}</c> or a number).
/// A single amount without a qualifier is a maximum (a budget is usually a ceiling), except for the
/// <c>min_price</c> subject.
/// </summary>
public static partial class BudgetParser
{
    private static readonly Dictionary<string, string> Currencies = new(StringComparer.OrdinalIgnoreCase)
    {
        ["eur"] = "EUR", ["euro"] = "EUR", ["euros"] = "EUR", ["€"] = "EUR",
        ["usd"] = "USD", ["dollar"] = "USD", ["dollars"] = "USD", ["$"] = "USD",
        ["gbp"] = "GBP", ["pound"] = "GBP", ["pounds"] = "GBP", ["£"] = "GBP",
        ["chf"] = "CHF", ["sek"] = "SEK", ["nok"] = "NOK", ["dkk"] = "DKK", ["pln"] = "PLN",
        ["cad"] = "CAD", ["aud"] = "AUD", ["jpy"] = "JPY", ["yen"] = "JPY", ["¥"] = "JPY",
    };

    private static readonly string[] MaxWords = ["under", "below", "max", "maximum", "up to", "upto", "less than", "no more than", "at most", "within", "<"];
    private static readonly string[] MinWords = ["over", "above", "min", "minimum", "at least", "more than", "from", "starting at", ">"];

    /// <summary>The budget in <paramref name="json"/> (a fact value), or null when it holds no amount.</summary>
    /// <param name="subject">The fact's normalized subject; <c>min_price</c> reads a lone amount as a minimum.</param>
    public static Budget? Parse(string json, string subject = "budget")
    {
        ArgumentNullException.ThrowIfNull(json);
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            return root.ValueKind switch
            {
                JsonValueKind.String => ParseText(root.GetString() ?? string.Empty, subject),
                JsonValueKind.Number when root.TryGetDecimal(out var amount) && amount >= 0 => Single(amount, null, subject),
                JsonValueKind.Object => ParseObject(root),
                _ => null,
            };
        }
        catch (JsonException)
        {
            return ParseText(json, subject);
        }
    }

    /// <summary>Parses free text such as <c>under 100 eur</c> or <c>50-100</c>.</summary>
    public static Budget? ParseText(string text, string subject = "budget")
    {
        ArgumentNullException.ThrowIfNull(text);
        var lower = text.Trim();
        var amounts = Amount().Matches(lower)
            .Select(m => decimal.TryParse(m.Value.Replace(",", string.Empty, StringComparison.Ordinal), NumberStyles.Number, CultureInfo.InvariantCulture, out var v) ? v : -1)
            .Where(v => v >= 0)
            .ToList();
        if (amounts.Count == 0)
        {
            return null;
        }

        var currency = CurrencyOf(lower);
        if (amounts.Count >= 2)
        {
            var (low, high) = amounts[0] <= amounts[1] ? (amounts[0], amounts[1]) : (amounts[1], amounts[0]);
            return new Budget(low, high, currency);
        }

        var amount = amounts[0];
        if (MinWords.Any(w => ContainsWord(lower, w)))
        {
            return new Budget(amount, null, currency);
        }

        return MaxWords.Any(w => ContainsWord(lower, w)) ? new Budget(null, amount, currency) : Single(amount, currency, subject);
    }

    private static Budget? ParseObject(JsonElement root)
    {
        var min = Number(root, "min");
        var max = Number(root, "max") ?? Number(root, "amount");
        if (min is null && max is null)
        {
            return null;
        }

        var currency = root.TryGetProperty("currency", out var c) && c.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(c.GetString())
            ? c.GetString()!.Trim().ToUpperInvariant()
            : null;
        return new Budget(min, max, currency);
    }

    private static decimal? Number(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number) && number >= 0
            ? number
            : null;

    private static Budget Single(decimal amount, string? currency, string subject) =>
        string.Equals(subject, "min_price", StringComparison.Ordinal) ? new Budget(amount, null, currency) : new Budget(null, amount, currency);

    private static string? CurrencyOf(string text)
    {
        foreach (var (token, code) in Currencies)
        {
            if (token.Length == 1 ? text.Contains(token, StringComparison.Ordinal) : ContainsWord(text, token))
            {
                return code;
            }
        }

        return null;
    }

    private static bool ContainsWord(string text, string word)
    {
        if (word.Length == 1)
        {
            return text.Contains(word, StringComparison.Ordinal);
        }

        var index = 0;
        while ((index = text.IndexOf(word, index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            var before = index == 0 || !char.IsLetter(text[index - 1]);
            var end = index + word.Length;
            var after = end >= text.Length || !char.IsLetter(text[end]);
            if (before && after)
            {
                return true;
            }

            index = end;
        }

        return false;
    }

    [GeneratedRegex(@"\d+(?:,\d{3})*(?:\.\d+)?", RegexOptions.CultureInvariant)]
    private static partial Regex Amount();
}
