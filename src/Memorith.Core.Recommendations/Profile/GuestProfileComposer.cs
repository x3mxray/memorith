using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Memorith.Core.Behaviour;
using Memorith.Core.Memory;
using Memorith.Core.Verticals;

namespace Memorith.Core.Recommendations;

/// <summary>Decay and scale of one behaviour dimension, as the Ingestion Worker maintains it (<c>Ingestion:Aggregates</c>).</summary>
/// <param name="HalfLife">The dimension's half-life; aggregates are read decayed to the guest's latest behaviour.</param>
/// <param name="Threshold">
/// The dimension's threshold. A decayed score <c>s</c> becomes the affinity score <c>s / (s + Threshold)</c>: 0.5 at
/// the threshold, approaching 1 for much stronger scores.
/// </param>
public sealed record DimensionScale(TimeSpan HalfLife, double Threshold);

/// <summary>How <see cref="GuestProfileComposer"/> turns facts and aggregates into a profile.</summary>
public sealed record ProfileCompositionSettings
{
    /// <summary>No pack: every predicate is neutral and budget and size parsing are off. Use <see cref="WithPack"/>.</summary>
    public static ProfileCompositionSettings Default { get; } = new();

    /// <summary>
    /// What each predicate means (from the tenant's pack): <see cref="PredicateSemantics.Negative"/> facts become
    /// exclusions, <see cref="PredicateSemantics.Positive"/> facts on an item field become affinities.
    /// </summary>
    public PredicateVocabulary Predicates { get; init; } = PredicateVocabulary.Empty;

    /// <summary>Budget subjects become <see cref="ProfileFilters.Budget"/> (<see cref="PackFeatures.Budget"/>).</summary>
    public bool BudgetFacts { get; init; }

    /// <summary>Size subjects become <see cref="ProfileFilters.Sizes"/> (<see cref="PackFeatures.Sizes"/>).</summary>
    public bool SizeFacts { get; init; }

    /// <summary>The pack's fact rules, resolved into <see cref="ProfileFilters.Rules"/> (T3c.5).</summary>
    public IReadOnlyList<FactRule> Rules { get; init; } = [];

    /// <summary>
    /// What the profile does with facts that are not about the guest (<see cref="MemoryFact.About"/>): with
    /// <see cref="AboutPolicy.Context"/> they never count, with <see cref="AboutPolicy.Companion"/> they are in the
    /// profile text (they shape the trip). Either way they are never the guest's own exclusions, affinities, budget
    /// or sizes; fact rules may still use them (a rule matches <c>about</c> itself).
    /// </summary>
    public AboutPolicy AboutOthers { get; init; } = AboutPolicy.Context;

    /// <summary>These settings with the predicates, built-in features, fact rules and about-policy of <paramref name="pack"/>.</summary>
    public ProfileCompositionSettings WithPack(VerticalPack pack)
    {
        ArgumentNullException.ThrowIfNull(pack);
        return this with
        {
            Predicates = pack.Predicates,
            BudgetFacts = pack.Features.Budget,
            SizeFacts = pack.Features.Sizes,
            Rules = pack.FactRules,
            AboutOthers = pack.AboutOthers,
        };
    }

    /// <summary>
    /// Attributes exclusions and affinities may name (<c>Catalog:FilterableAttributes</c>). A fact subject that
    /// matches one (ignoring case and underscores, e.g. <c>olfactory_family</c> and <c>olfactoryFamily</c>) is written
    /// with the attribute's own name.
    /// </summary>
    public IReadOnlyList<string> FilterableAttributes { get; init; } = [];

    /// <summary>
    /// Extra fact subjects mapped to a product field (e.g. <c>colour</c> → <c>color</c>). Added to the built-in
    /// mapping of <c>brand</c>, <c>category</c> and <c>sku</c> subjects.
    /// </summary>
    public IReadOnlyDictionary<string, string> SubjectFields { get; init; } = new Dictionary<string, string>();

    /// <summary>The category a size subject applies to (e.g. <c>shoe_size</c> → <c>Shoes</c>); unmapped sizes apply to every category.</summary>
    public IReadOnlyDictionary<string, string> SizeCategories { get; init; } = new Dictionary<string, string>();

    /// <summary>Most facts listed in the profile text (highest confidence first).</summary>
    public int MaxFacts { get; init; } = 50;

    /// <summary>Most affinities kept in <see cref="ComposedProfile.TopAffinities"/>.</summary>
    public int MaxAffinities { get; init; } = 20;

    /// <summary>Most keys per behaviour dimension named in the profile text.</summary>
    public int TopKeysPerDimension { get; init; } = 5;

    /// <summary>
    /// A behaviour key is named in the profile text only when its decayed score is at least this share of the
    /// dimension's threshold (weak, one-off interest stays out of the embedding).
    /// </summary>
    public double MinTextShare { get; init; } = 0.5;

    /// <summary>Behaviour affinities below this normalized score are dropped.</summary>
    public double MinAffinityScore { get; init; } = 0.1;

    /// <summary>The profile text is cut to this many characters.</summary>
    public int MaxTextChars { get; init; } = 4000;

    /// <summary>Decay and scale per dimension; a dimension that is missing is ignored.</summary>
    public IReadOnlyDictionary<AffinityDimension, DimensionScale> Dimensions { get; init; } = new Dictionary<AffinityDimension, DimensionScale>
    {
        [AffinityDimension.Brand] = new(TimeSpan.FromDays(30), 5),
        [AffinityDimension.Category] = new(TimeSpan.FromDays(30), 5),
        [AffinityDimension.PriceBand] = new(TimeSpan.FromDays(60), 6),
    };
}

/// <summary>
/// What <see cref="GuestProfileComposer"/> produced: the text to embed (with its hash) and the structured parts of
/// <see cref="GuestProfile"/>.
/// </summary>
/// <param name="Text">The profile text; empty when the guest has nothing worth embedding.</param>
/// <param name="TextHash">SHA-256 (hex) of <paramref name="Text"/>; the embedding is recomputed only when it changes.</param>
public sealed record ComposedProfile(string Text, string TextHash, ProfileFilters Filters, IReadOnlyList<Affinity> TopAffinities)
{
    /// <summary>True when there is nothing to store: no text, no filters and no affinities.</summary>
    public bool IsEmpty =>
        Text.Length == 0 && TopAffinities.Count == 0 && Filters.Exclusions.Count == 0 && Filters.Budget is null
        && Filters.Sizes.Count == 0 && Filters.AlreadyBought.Count == 0 && Filters.Rules.Count == 0;
}

/// <summary>
/// Builds a guest's profile from active facts, behaviour aggregates and already-bought SKUs (architecture §5.1,
/// T3.1): the profile text that is embedded, the hard <see cref="ProfileFilters"/> and the normalized
/// <see cref="Affinity"/> list the engine scores with. Pure and deterministic: the same memory always gives the
/// same text, so an unchanged memory never needs a new embedding.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Only <see cref="FactStatus.Active"/> facts that have not passed <c>expires_at</c> count; superseded,
/// expired, erased and rejected facts never reach the profile.</item>
/// <item>Negative facts (predicates the pack marks <see cref="PredicateSemantics.Negative"/>, such as <c>avoids</c>)
/// become exclusions and are left out of the text: embeddings do not understand negation, so "Avoids leather" would
/// pull leather products closer.</item>
/// <item>When the pack switches them on: budget facts (subject <c>budget</c>, <c>price_range</c>, <c>max_price</c>,
/// <c>min_price</c>) become <see cref="ProfileFilters.Budget"/> (the most recent wins); size facts (subject
/// <c>size</c> or ending in <c>_size</c>) become <see cref="ProfileFilters.Sizes"/>.</item>
/// <item>Positive facts (<see cref="PredicateSemantics.Positive"/>, such as <c>prefers</c>) on a product field become affinities scored by
/// their confidence; behaviour aggregates become affinities scored <c>s / (s + threshold)</c>, with <c>s</c>
/// decayed to the guest's latest behaviour (so a rebuild of the same memory is identical). Product (SKU)
/// aggregates are not affinities: they mostly echo recent views, and orders are in
/// <see cref="ProfileFilters.AlreadyBought"/>.</item>
/// </list>
/// </remarks>
public static class GuestProfileComposer
{
    private static readonly HashSet<string> BudgetSubjects = new(["budget", "price_range", "max_price", "min_price", "spending_limit"], StringComparer.Ordinal);

    private static readonly Dictionary<string, string> BuiltInFields = new(StringComparer.Ordinal)
    {
        ["brand"] = ProductFields.Brand,
        ["brands"] = ProductFields.Brand,
        ["favourite_brand"] = ProductFields.Brand,
        ["favorite_brand"] = ProductFields.Brand,
        ["category"] = ProductFields.Category,
        ["categories"] = ProductFields.Category,
        ["product_category"] = ProductFields.Category,
        ["product_type"] = ProductFields.Category,
        ["sku"] = ProductFields.Sku,
    };

    private static readonly (AffinityDimension Dimension, string Field, string Heading)[] TextDimensions =
    [
        (AffinityDimension.Brand, ProductFields.Brand, "Brands they engage with most"),
        (AffinityDimension.Category, ProductFields.Category, "Categories they engage with most"),
        (AffinityDimension.PriceBand, ProductFields.PriceBand, "Usual price bands"),
    ];

    public static ComposedProfile Compose(
        IReadOnlyList<MemoryFact> facts,
        IReadOnlyList<BehaviourAggregate> aggregates,
        IReadOnlyList<string> alreadyBought,
        DateTimeOffset now,
        ProfileCompositionSettings? settings = null)
    {
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(aggregates);
        ArgumentNullException.ThrowIfNull(alreadyBought);
        settings ??= ProfileCompositionSettings.Default;

        var live = facts
            .Where(f => f.Status == FactStatus.Active && (f.ExpiresAt is not { } expires || expires > now))
            .OrderBy(f => f.Id)
            .ToList();
        var fields = new FieldResolver(settings);

        var exclusions = new List<Exclusion>();
        var sizes = new List<SizePreference>();
        var factAffinities = new List<Affinity>();
        var textFacts = new List<MemoryFact>();
        MemoryFact? budgetFact = null;
        Budget? budget = null;

        foreach (var fact in live)
        {
            var subject = Normalize(fact.Subject);
            var predicate = Normalize(fact.Predicate);
            var values = ValuesOf(fact.Value);

            // A fact about someone else is never the guest's own taste; a companion's still describes the trip.
            if (fact.About != FactAbout.Self)
            {
                if (settings.AboutOthers == AboutPolicy.Companion && fact.About == FactAbout.Companion && !settings.Predicates.IsNegative(predicate))
                {
                    textFacts.Add(fact);
                }

                continue;
            }

            if (settings.Predicates.IsNegative(predicate))
            {
                foreach (var value in values)
                {
                    exclusions.Add(new Exclusion(fields.FieldFor(subject) ?? subject, value, fact.Id));
                }

                continue;
            }

            textFacts.Add(fact);

            if (settings.BudgetFacts && BudgetSubjects.Contains(subject))
            {
                if (BudgetParser.Parse(fact.Value, subject) is { } parsed
                    && (budgetFact is null || fact.UpdatedAt > budgetFact.UpdatedAt || (fact.UpdatedAt == budgetFact.UpdatedAt && fact.Id.CompareTo(budgetFact.Id) > 0)))
                {
                    budgetFact = fact;
                    budget = parsed;
                }

                continue;
            }

            if (settings.SizeFacts && (subject == "size" || subject.EndsWith("_size", StringComparison.Ordinal)))
            {
                settings.SizeCategories.TryGetValue(subject, out var category);
                foreach (var value in values)
                {
                    sizes.Add(new SizePreference(value, category));
                    if (BareSize(value) is { } bare)
                    {
                        sizes.Add(new SizePreference(bare, category));
                    }
                }

                continue;
            }

            if (settings.Predicates.IsPositive(predicate) && fields.FieldFor(subject) is { } field)
            {
                foreach (var value in values)
                {
                    factAffinities.Add(new Affinity(field, value, Round(fact.Confidence), AffinityOrigin.Fact, null, fact.Id));
                }
            }
        }

        var filters = new ProfileFilters
        {
            Exclusions = [.. exclusions
                .DistinctBy(e => (e.Field.ToUpperInvariant(), e.Value.ToUpperInvariant()))
                .OrderBy(e => e.Field, StringComparer.Ordinal).ThenBy(e => e.Value, StringComparer.Ordinal)],
            Budget = budget,
            Sizes = [.. sizes
                .DistinctBy(s => (s.Value.ToUpperInvariant(), s.Category?.ToUpperInvariant()))
                .OrderBy(s => s.Category ?? string.Empty, StringComparer.Ordinal).ThenBy(s => s.Value, StringComparer.Ordinal)],
            AlreadyBought = [.. alreadyBought
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.Trim())
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)],
            Rules = FactRuleResolver.Resolve(live, settings.Rules, settings.Predicates),
        };

        var decayed = Decayed(aggregates, settings);
        var affinities = Affinities(factAffinities, decayed, filters.Exclusions, settings);
        var text = Text(textFacts, decayed, settings);
        return new ComposedProfile(text, text.Length == 0 ? string.Empty : Sha256(text), filters, affinities);
    }

    /// <summary>
    /// The <c>profile_hash</c>: identifies one profile version from the hash of the embedded text, the filters and
    /// the affinities, so caches keyed by it change exactly when the profile does.
    /// </summary>
    public static string ProfileHash(string? embeddedTextHash, ProfileFilters filters, IReadOnlyList<Affinity> affinities)
    {
        ArgumentNullException.ThrowIfNull(filters);
        ArgumentNullException.ThrowIfNull(affinities);
        var builder = new StringBuilder();
        builder.Append("v1\n").Append(embeddedTextHash ?? "-").Append('\n');
        foreach (var e in filters.Exclusions)
        {
            builder.Append("x\t").Append(e.Field).Append('\t').Append(e.Value).Append('\t').Append(e.FactId?.ToString("N") ?? "-").Append('\n');
        }

        if (filters.Budget is { } b)
        {
            builder.Append("b\t").Append(Format(b.Min)).Append('\t').Append(Format(b.Max)).Append('\t').Append(b.Currency ?? "-").Append('\n');
        }

        foreach (var s in filters.Sizes)
        {
            builder.Append("s\t").Append(s.Value).Append('\t').Append(s.Category ?? "-").Append('\n');
        }

        foreach (var sku in filters.AlreadyBought)
        {
            builder.Append("o\t").Append(sku).Append('\n');
        }

        // Fired fact rules (T3c.5); none for a profile without rules, so earlier hashes are unchanged.
        foreach (var r in filters.Rules)
        {
            builder.Append("r\t").Append(r.RuleId).Append('\t').Append(r.Value ?? "-").Append('\t').Append(r.ExplanationKey).Append('\t').Append(r.Label)
                .Append('\t').Append(string.Join(',', r.FactIds.Select(id => id.ToString("N")))).Append('\n');
            foreach (var e in r.Effects)
            {
                builder.Append("re\t").Append(e.Type).Append('\t').Append(e.Attribute ?? "-").Append('\t').Append(e.Value).Append('\t').Append(e.Comparison)
                    .Append('\t').Append(e.Weight.ToString("0.###", CultureInfo.InvariantCulture)).Append('\t').Append(string.Join(',', e.Kinds)).Append('\n');
            }
        }

        foreach (var a in affinities)
        {
            builder.Append("a\t").Append(a.Field).Append('\t').Append(a.Value).Append('\t')
                .Append(a.Score.ToString("0.###", CultureInfo.InvariantCulture)).Append('\t').Append(a.Origin)
                .Append('\t').Append(a.Label ?? "-").Append('\t').Append(a.FactId?.ToString("N") ?? "-").Append('\n');
        }

        return Sha256(builder.ToString());
    }

    /// <summary>SHA-256 of <paramref name="text"/> (UTF-8), as lower-case hex.</summary>
    public static string Sha256(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    /// <summary>
    /// The aggregates' scores decayed to the guest's <b>latest behaviour</b> (the newest <c>updated_at</c>), not to
    /// the build time: relative recency still counts, but a rebuild with no new behaviour gives exactly the same
    /// scores, so the profile hash only changes when the memory does. A dormant guest keeps the preferences they had
    /// when last active, which is still the best guess when they come back.
    /// </summary>
    private static List<(AffinityDimension Dimension, string Key, double Score, double Threshold)> Decayed(
        IReadOnlyList<BehaviourAggregate> aggregates, ProfileCompositionSettings settings)
    {
        var result = new List<(AffinityDimension, string, double, double)>();
        if (aggregates.Count == 0)
        {
            return result;
        }

        var reference = aggregates.Max(a => a.UpdatedAt);
        foreach (var aggregate in aggregates)
        {
            if (!settings.Dimensions.TryGetValue(aggregate.Dimension, out var scale) || scale.HalfLife <= TimeSpan.Zero || scale.Threshold <= 0)
            {
                continue;
            }

            var score = aggregate.ScoreAt(reference, scale.HalfLife);
            if (score > 0)
            {
                result.Add((aggregate.Dimension, aggregate.Key, score, scale.Threshold));
            }
        }

        return result;
    }

    private static List<Affinity> Affinities(
        List<Affinity> fromFacts,
        List<(AffinityDimension Dimension, string Key, double Score, double Threshold)> decayed,
        IReadOnlyList<Exclusion> exclusions,
        ProfileCompositionSettings settings)
    {
        var all = new List<Affinity>(fromFacts);
        foreach (var (dimension, key, score, threshold) in decayed)
        {
            var field = FieldOf(dimension);
            var normalized = Round(score / (score + threshold));
            if (field is not null && normalized >= settings.MinAffinityScore)
            {
                all.Add(new Affinity(field, key, normalized));
            }
        }

        var excluded = exclusions.Select(e => (e.Field.ToUpperInvariant(), e.Value.Trim().ToUpperInvariant())).ToHashSet();
        return [.. all
            .Where(a => !excluded.Contains((a.Field.ToUpperInvariant(), a.Value.Trim().ToUpperInvariant())))
            .GroupBy(a => (a.Field.ToUpperInvariant(), a.Value.Trim().ToUpperInvariant()))
            .Select(g => g
                .OrderByDescending(a => a.Score)
                .ThenBy(a => a.Origin == AffinityOrigin.Fact ? 0 : 1)
                .ThenBy(a => a.FactId)
                .First())
            .OrderByDescending(a => a.Score)
            .ThenBy(a => a.Field, StringComparer.Ordinal)
            .ThenBy(a => a.Value, StringComparer.Ordinal)
            .Take(Math.Max(0, settings.MaxAffinities))];
    }

    private static string Text(
        List<MemoryFact> facts,
        List<(AffinityDimension Dimension, string Key, double Score, double Threshold)> decayed,
        ProfileCompositionSettings settings)
    {
        var lines = facts
            .Where(f => !string.IsNullOrWhiteSpace(f.Text))
            .OrderByDescending(f => f.Confidence).ThenBy(f => f.Id)
            .Take(Math.Max(0, settings.MaxFacts))
            .Select(f => f.Text.Trim().ReplaceLineEndings(" "))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

        var builder = new StringBuilder();
        if (lines.Count > 0)
        {
            builder.Append("What the shopper told us:\n");
            foreach (var line in lines)
            {
                builder.Append("- ").Append(line).Append('\n');
            }
        }

        foreach (var (dimension, _, heading) in TextDimensions)
        {
            var keys = decayed
                .Where(d => d.Dimension == dimension && d.Score >= d.Threshold * settings.MinTextShare)
                .OrderByDescending(d => d.Score).ThenBy(d => d.Key, StringComparer.Ordinal)
                .Take(Math.Max(0, settings.TopKeysPerDimension))
                .Select(d => d.Key)
                .ToList();
            if (keys.Count > 0)
            {
                builder.Append(heading).Append(": ").Append(string.Join(", ", keys)).Append('\n');
            }
        }

        var text = builder.ToString().TrimEnd();
        return text.Length > settings.MaxTextChars ? text[..settings.MaxTextChars] : text;
    }

    private static string? FieldOf(AffinityDimension dimension) => dimension switch
    {
        AffinityDimension.Brand => ProductFields.Brand,
        AffinityDimension.Category => ProductFields.Category,
        AffinityDimension.PriceBand => ProductFields.PriceBand,
        _ => null,
    };

    /// <summary>The fact's value as one or more trimmed strings: a string, each string of an array, or a scalar.</summary>
    internal static List<string> ValuesOf(string json)
    {
        var values = new List<string>();
        try
        {
            using var document = JsonDocument.Parse(json);
            Collect(document.RootElement, values);
        }
        catch (JsonException)
        {
            if (!string.IsNullOrWhiteSpace(json))
            {
                values.Add(json.Trim());
            }
        }

        return values;

        static void Collect(JsonElement element, List<string> into)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String when !string.IsNullOrWhiteSpace(element.GetString()):
                    into.Add(element.GetString()!.Trim());
                    break;
                case JsonValueKind.Number:
                    into.Add(element.GetRawText());
                    break;
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray())
                    {
                        if (item.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                        {
                            Collect(item, into);
                        }
                    }

                    break;
                default:
                    break;
            }
        }
    }

    /// <summary>"eu 43" → "43": a size with a sizing-system prefix also matches catalogs that list the bare size.</summary>
    private static string? BareSize(string value)
    {
        var parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length == 2 && parts[0].Length <= 3 && parts[0].All(char.IsLetter) ? parts[1] : null;
    }

    private static string Normalize(string value) =>
        value.Trim().ToLowerInvariant().Replace(' ', '_').Replace('-', '_');

    private static double Round(double value) => Math.Round(Math.Clamp(value, 0, 1), 3, MidpointRounding.AwayFromZero);

    private static string Format(decimal? value) => value?.ToString("0.##", CultureInfo.InvariantCulture) ?? "-";

    /// <summary>Maps a normalized fact subject to a product field, or null when it names none.</summary>
    private sealed class FieldResolver
    {
        private readonly Dictionary<string, string> _fields = new(BuiltInFields, StringComparer.Ordinal);

        public FieldResolver(ProfileCompositionSettings settings)
        {
            foreach (var attribute in settings.FilterableAttributes.Where(a => !string.IsNullOrWhiteSpace(a)))
            {
                _fields.TryAdd(Squash(attribute), attribute.Trim());
            }

            foreach (var (subject, field) in settings.SubjectFields)
            {
                if (!string.IsNullOrWhiteSpace(subject) && !string.IsNullOrWhiteSpace(field))
                {
                    _fields[Normalize(subject)] = field.Trim();
                }
            }
        }

        public string? FieldFor(string subject) =>
            _fields.TryGetValue(subject, out var field) || _fields.TryGetValue(Squash(subject), out field) ? field : null;

        private static string Squash(string value) => value.Trim().Replace("_", string.Empty, StringComparison.Ordinal).ToLowerInvariant();
    }
}
