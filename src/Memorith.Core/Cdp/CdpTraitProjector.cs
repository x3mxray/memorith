using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Memorith.Core.Behaviour;
using Memorith.Core.Memory;
using Memorith.Core.Verticals;

namespace Memorith.Core.Cdp;

/// <summary>What the projection needs from the tenant's pack and configuration.</summary>
/// <param name="Prefix">The key prefix (<c>Cdp:Traits:Prefix</c>, default <c>memory</c>; ADR-0017).</param>
/// <param name="Traits">The pack's trait map.</param>
/// <param name="Predicates">The pack's predicates: negative facts never become a trait value.</param>
/// <param name="AboutOthers">The pack's policy for facts about others: only <see cref="AboutPolicy.Companion"/> lets a companion's fact count.</param>
/// <param name="HalfLives">The behaviour decay per aggregate dimension (<c>Ingestion:Aggregates</c>); a missing one counts as 30 days.</param>
public sealed record CdpTraitProjectionSettings(
    string Prefix,
    IReadOnlyList<CdpTrait> Traits,
    PredicateVocabulary Predicates,
    AboutPolicy AboutOthers,
    IReadOnlyDictionary<AffinityDimension, TimeSpan> HalfLives)
{
    /// <summary>The settings for a tenant's pack.</summary>
    public static CdpTraitProjectionSettings For(VerticalPack pack, string prefix, IReadOnlyDictionary<AffinityDimension, TimeSpan> halfLives)
    {
        ArgumentNullException.ThrowIfNull(pack);
        return new CdpTraitProjectionSettings(prefix, pack.CdpTraits, pack.Predicates, pack.AboutOthers, halfLives);
    }
}

/// <summary>A guest's projected traits: CDP key → flat value (string, number or boolean), ordered by key.</summary>
public sealed class CdpTraitSnapshot
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    public CdpTraitSnapshot(IEnumerable<KeyValuePair<string, object>> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        Values = new SortedDictionary<string, object>(values.ToDictionary(v => v.Key, v => v.Value, StringComparer.Ordinal), StringComparer.Ordinal);
    }

    public static CdpTraitSnapshot Empty { get; } = new([]);

    public IReadOnlyDictionary<string, object> Values { get; }

    public bool IsEmpty => Values.Count == 0;

    /// <summary>The snapshot as a JSON object (stored as <c>cdp_sync_state.traits</c>).</summary>
    public string ToJson() => JsonSerializer.Serialize(Values, Json);

    /// <summary>
    /// SHA-256 (lower-case hex) of the snapshot and the sinks it goes to, so a changed value, type or sink list gives a
    /// new hash and an unchanged one costs no CDP call.
    /// </summary>
    public string Hash(IEnumerable<string> sinks)
    {
        ArgumentNullException.ThrowIfNull(sinks);
        var text = new StringBuilder();
        text.Append(string.Join(',', sinks.Order(StringComparer.Ordinal))).Append('\n');
        foreach (var (key, value) in Values)
        {
            text.Append(key).Append('=').Append(value.GetType().Name).Append(':').Append(JsonSerializer.Serialize(value, Json)).Append('\n');
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }
}

/// <summary>
/// Turns a guest's memory into CDP traits through the pack's trait map (architecture §6.2, ADR-0018). Pure: no
/// database, clock or CDP; the caller passes the guest's facts and aggregates and <c>now</c>.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><b>Facts</b> (<c>fact:{subject}</c>): active, unexpired facts with the subject (ignoring case), not of a
/// negative predicate, about the guest (or a companion when the pack's policy is <see cref="AboutPolicy.Companion"/>).
/// <c>latest</c> takes the most recently updated one; <c>top</c> the <c>top</c> distinct values by confidence, then
/// recency. With the trait's <c>values</c>, each fact value becomes the first listed value it contains as a whole word
/// ("family 2+2" → <c>family</c>), and a value with none of them is left out.</item>
/// <item><b>Aggregates</b> (<c>aggregate:{dimension}</c>: <c>brand</c>, <c>category</c>, <c>price_band</c>,
/// <c>product</c>): keys by score, decayed to the dimension's latest update (so the result doesn't depend on when it
/// runs). <c>latest</c> takes the strongest key.</item>
/// <item><b>Profile</b> (<c>profile:{field}</c>, <see cref="ProfileFields"/>): <c>lastMemoryUpdate</c>, the most
/// recent change of an active fact.</item>
/// </list>
/// A value that doesn't fit the trait's type is left out. A list is one string joined with <see cref="ListSeparator"/>
/// (CDP values are flat, ADR-0017/0018); a date is ISO 8601 in UTC; strings are cut to <see cref="MaxStringLength"/>.
/// </remarks>
public static class CdpTraitProjector
{
    /// <summary>Joins the values of a list trait.</summary>
    public const string ListSeparator = "|";

    /// <summary>Longest string value sent; longer ones are cut.</summary>
    public const int MaxStringLength = 256;

    /// <summary>The profile fields a trait can read (<c>profile:{field}</c>).</summary>
    public static IReadOnlyList<string> ProfileFields { get; } = ["lastMemoryUpdate"];

    private static readonly TimeSpan DefaultHalfLife = TimeSpan.FromDays(30);

    public static CdpTraitSnapshot Project(
        IEnumerable<MemoryFact> facts,
        IEnumerable<BehaviourAggregate> aggregates,
        DateTimeOffset now,
        CdpTraitProjectionSettings settings)
    {
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(aggregates);
        ArgumentNullException.ThrowIfNull(settings);

        var active = facts.Where(f => f.Status == FactStatus.Active && (f.ExpiresAt is null || f.ExpiresAt > now)).ToList();
        var byDimension = aggregates.GroupBy(a => a.Dimension).ToDictionary(g => g.Key, g => g.ToList());
        var values = new List<KeyValuePair<string, object>>();
        foreach (var trait in settings.Traits)
        {
            var value = trait.Source switch
            {
                CdpTraitSource.Fact => FromFacts(trait, active, settings),
                CdpTraitSource.Aggregate => FromAggregates(trait, byDimension, settings),
                CdpTraitSource.Profile => FromProfile(trait, active),
                _ => null,
            };

            if (value is not null)
            {
                values.Add(new(CdpKeys.Compose(settings.Prefix, trait.Key), value));
            }
        }

        return new CdpTraitSnapshot(values);
    }

    private static object? FromFacts(CdpTrait trait, List<MemoryFact> facts, CdpTraitProjectionSettings settings)
    {
        var matching = facts
            .Where(f => string.Equals(f.Subject, trait.SourceName, StringComparison.OrdinalIgnoreCase)
                        && !settings.Predicates.IsNegative(f.Predicate)
                        && (f.About == FactAbout.Self || (f.About == FactAbout.Companion && settings.AboutOthers == AboutPolicy.Companion)))
            .ToList();
        if (matching.Count == 0)
        {
            return null;
        }

        if (trait.Reduction == CdpTraitReduction.Top)
        {
            var top = matching
                .OrderByDescending(f => f.Confidence)
                .ThenByDescending(f => f.UpdatedAt)
                .ThenBy(f => f.Id)
                .Select(f => Categorize(trait, FactValueText(f.Value)))
                .Where(v => v.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(trait.Top)
                .ToList();
            return top.Count == 0 ? null : Cut(string.Join(ListSeparator, top));
        }

        var latest = matching.OrderByDescending(f => f.UpdatedAt).ThenByDescending(f => f.Id).First();
        return trait.Values is null
            ? Convert(trait.Type, FactValue(latest.Value))
            : Convert(trait.Type, Categorize(trait, FactValueText(latest.Value)));
    }

    /// <summary>
    /// With the trait's <see cref="CdpTrait.Values"/>: the first of them <paramref name="text"/> contains as a whole word,
    /// in the pack's spelling, or empty when it contains none. Without them: <paramref name="text"/> unchanged.
    /// </summary>
    private static string Categorize(CdpTrait trait, string text)
    {
        if (trait.Values is not { } values)
        {
            return text;
        }

        foreach (var value in values)
        {
            if (PhraseMatcher.Contains(text, value))
            {
                return value;
            }
        }

        return string.Empty;
    }

    private static object? FromAggregates(CdpTrait trait, Dictionary<AffinityDimension, List<BehaviourAggregate>> byDimension, CdpTraitProjectionSettings settings)
    {
        if (!TryParseDimension(trait.SourceName, out var dimension) || !byDimension.TryGetValue(dimension, out var list) || list.Count == 0)
        {
            return null;
        }

        var halfLife = settings.HalfLives.TryGetValue(dimension, out var h) && h > TimeSpan.Zero ? h : DefaultHalfLife;
        var at = list.Max(a => a.UpdatedAt);
        var keys = list
            .Select(a => (a.Key, Score: a.ScoreAt(at, halfLife)))
            .Where(a => a.Score > 0)
            .OrderByDescending(a => a.Score)
            .ThenBy(a => a.Key, StringComparer.Ordinal)
            .Select(a => a.Key)
            .Take(trait.Reduction == CdpTraitReduction.Top ? trait.Top : 1)
            .ToList();
        if (keys.Count == 0)
        {
            return null;
        }

        return trait.Reduction == CdpTraitReduction.Top ? Cut(string.Join(ListSeparator, keys)) : Convert(trait.Type, keys[0]);
    }

    private static object? FromProfile(CdpTrait trait, List<MemoryFact> facts)
    {
        if (string.Equals(trait.SourceName, "lastMemoryUpdate", StringComparison.OrdinalIgnoreCase))
        {
            return facts.Count == 0 ? null : Convert(trait.Type, facts.Max(f => f.UpdatedAt));
        }

        return null;
    }

    /// <summary>Whether <paramref name="name"/> names an aggregate dimension (<c>price_band</c>, <c>priceBand</c>, <c>brand</c>, ...).</summary>
    public static bool TryParseDimension(string? name, out AffinityDimension dimension)
    {
        var squashed = (name ?? string.Empty).Replace("_", string.Empty, StringComparison.Ordinal).Replace("-", string.Empty, StringComparison.Ordinal);
        return Enum.TryParse(squashed, ignoreCase: true, out dimension) && Enum.IsDefined(dimension) && !int.TryParse(squashed, out _);
    }

    /// <summary>A fact's JSON value as a CLR value: string, double, bool, or the JSON text of an object or array.</summary>
    private static object? FactValue(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            return root.ValueKind switch
            {
                JsonValueKind.String => root.GetString(),
                JsonValueKind.Number => root.GetDouble(),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Null or JsonValueKind.Undefined => null,
                _ => root.GetRawText(),
            };
        }
        catch (JsonException)
        {
            return json;
        }
    }

    private static string FactValueText(string json) => FactValue(json) switch
    {
        null => string.Empty,
        string s => s.Trim(),
        bool b => b ? "true" : "false",
        double d => d.ToString(CultureInfo.InvariantCulture),
        var other => other.ToString() ?? string.Empty,
    };

    private static object? Convert(CdpTraitValueType type, object? value)
    {
        switch (value)
        {
            case null:
                return null;
            case string s when s.Trim().Length == 0:
                return null;
        }

        return type switch
        {
            CdpTraitValueType.Number => value switch
            {
                double d when double.IsFinite(d) => d,
                string s => FirstNumber(s),
                _ => null,
            },
            CdpTraitValueType.Boolean => value switch
            {
                bool b => b,
                string s when s.Trim().ToLowerInvariant() is "true" or "yes" => true,
                string s when s.Trim().ToLowerInvariant() is "false" or "no" => false,
                _ => null,
            },
            CdpTraitValueType.Date => value switch
            {
                DateTimeOffset at => Iso(at),
                string s when DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) => Iso(at),
                _ => null,
            },
            _ => Cut(value switch
            {
                string s => s.Trim(),
                bool b => b ? "true" : "false",
                double d => d.ToString(CultureInfo.InvariantCulture),
                DateTimeOffset at => Iso(at),
                var other => other.ToString() ?? string.Empty,
            }),
        };
    }

    private static string Iso(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static string Cut(string text) => text.Length <= MaxStringLength ? text : text[..MaxStringLength];

    /// <summary>The first number in a text ("2 hours" → 2, "1.5h" → 1.5), or null.</summary>
    private static object? FirstNumber(string text)
    {
        var start = -1;
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsAsciiDigit(text[i]))
            {
                start = i;
                break;
            }
        }

        if (start < 0)
        {
            return null;
        }

        var end = start;
        var dot = false;
        while (end < text.Length && (char.IsAsciiDigit(text[end]) || (text[end] == '.' && !dot && end + 1 < text.Length && char.IsAsciiDigit(text[end + 1]))))
        {
            dot |= text[end] == '.';
            end++;
        }

        return double.Parse(text.AsSpan(start, end - start), CultureInfo.InvariantCulture);
    }
}
