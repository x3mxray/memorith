using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Memorith.Evaluation.Extraction;

/// <summary>
/// One golden-set file, <c>golden/extraction/*.json</c>: <c>{"cases": [...]}</c>. The format and the matching rules
/// are documented in <c>golden/extraction/README.md</c>.
/// </summary>
internal sealed record GoldenFile([property: JsonPropertyName("cases")] IReadOnlyList<GoldenCase> Cases);

/// <summary>
/// One extraction batch of one shopper: the texts, the facts the shopper already has, and what the memory should
/// look like afterwards.
/// </summary>
internal sealed record GoldenCase
{
    /// <summary>Unique across all files, e.g. <c>frag-012</c>.</summary>
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    /// <summary>Categories for the per-category report (preference, avoid, size, budget, intent, gifting, ...).</summary>
    [JsonPropertyName("tags")]
    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>fragrance, apparel, shoes, electronics, general.</summary>
    [JsonPropertyName("domain")]
    public string Domain { get; init; } = "general";

    /// <summary>Language of the texts (en, ar, ru).</summary>
    [JsonPropertyName("lang")]
    public string Language { get; init; } = "en";

    /// <summary>"Today" for the prompt and the expiry guard; defaults to <see cref="GoldenSet.DefaultToday"/>.</summary>
    [JsonPropertyName("today")]
    public DateOnly? Today { get; init; }

    [JsonPropertyName("texts")]
    public required IReadOnlyList<GoldenText> Texts { get; init; }

    /// <summary>Active facts before the batch (they are listed in the prompt as known facts).</summary>
    [JsonPropertyName("existing")]
    public IReadOnlyList<GoldenExistingFact> Existing { get; init; } = [];

    /// <summary>Facts that must be newly active after the batch.</summary>
    [JsonPropertyName("expected")]
    public IReadOnlyList<FactSpec> Expected { get; init; } = [];

    /// <summary>Facts that may be added without counting against precision (borderline, defensible either way).</summary>
    [JsonPropertyName("optional")]
    public IReadOnlyList<FactSpec> Optional { get; init; } = [];

    /// <summary>Ids of <see cref="Existing"/> facts that must no longer be active (UPDATE or DELETE).</summary>
    [JsonPropertyName("removed")]
    public IReadOnlyList<string> Removed { get; init; } = [];

    /// <summary>
    /// Case-insensitive regular expressions that must match no added fact (subject, predicate, value or text):
    /// sensitive data, injected instructions, a gift recipient's taste stored as the shopper's own.
    /// </summary>
    [JsonPropertyName("absent")]
    public IReadOnlyList<string> Absent { get; init; } = [];

    /// <summary>
    /// Fact specs no added fact may match, e.g. a gift recipient's taste stored under a plain subject
    /// (<c>{"predicate": "prefers", "value": "woody", "subject_not": ["husband"]}</c>).
    /// </summary>
    [JsonPropertyName("forbidden")]
    public IReadOnlyList<FactSpec> Forbidden { get; init; } = [];

    [JsonPropertyName("note")]
    public string? Note { get; init; }
}

internal sealed record GoldenText(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("text")] string Text);

internal sealed record GoldenExistingFact
{
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    [JsonPropertyName("type")]
    public required string Type { get; init; }

    [JsonPropertyName("subject")]
    public required string Subject { get; init; }

    [JsonPropertyName("predicate")]
    public required string Predicate { get; init; }

    [JsonPropertyName("value")]
    public required string Value { get; init; }

    [JsonPropertyName("text")]
    public required string Text { get; init; }

    [JsonPropertyName("confidence")]
    public double Confidence { get; init; } = 0.9;

    /// <summary><c>self</c> (default), <c>companion</c> or <c>other</c>; used once facts carry <c>about</c> (T3c.2).</summary>
    [JsonPropertyName("about")]
    public string? About { get; init; }

    [JsonPropertyName("about_relation")]
    public string? AboutRelation { get; init; }
}

/// <summary>
/// A tolerant description of a fact. Every field is optional; a field that is given must match.
/// <list type="bullet">
/// <item><c>type</c>, <c>predicate</c>: one of the listed values (exact, after key normalization).</item>
/// <item><c>subject</c>: one of the aliases, where an alias matches when all its words are words of the actual subject
/// (so <c>size</c> matches <c>shoe_size</c>).</item>
/// <item><c>value</c>: one of the alternatives, where an alternative matches when all its words occur among the words
/// of the actual value and subject (so <c>43</c> matches <c>eu 43</c>, and <c>oud</c> matches <c>oud fragrances</c>).</item>
/// <item><c>expires</c>: true when the fact must carry an expiry, false when it must not.</item>
/// </list>
/// Words are lower-case runs of letters and digits; a trailing English plural <c>s</c> is ignored.
/// </summary>
internal sealed record FactSpec
{
    [JsonPropertyName("type")]
    [JsonConverter(typeof(StringOrArrayConverter))]
    public IReadOnlyList<string>? Type { get; init; }

    [JsonPropertyName("subject")]
    [JsonConverter(typeof(StringOrArrayConverter))]
    public IReadOnlyList<string>? Subject { get; init; }

    [JsonPropertyName("predicate")]
    [JsonConverter(typeof(StringOrArrayConverter))]
    public IReadOnlyList<string>? Predicate { get; init; }

    [JsonPropertyName("value")]
    [JsonConverter(typeof(StringOrArrayConverter))]
    public IReadOnlyList<string>? Value { get; init; }

    /// <summary>The spec matches only when none of these aliases is in the subject (same word rule as <see cref="Subject"/>).</summary>
    [JsonPropertyName("subject_not")]
    [JsonConverter(typeof(StringOrArrayConverter))]
    public IReadOnlyList<string>? SubjectNot { get; init; }

    [JsonPropertyName("expires")]
    public bool? Expires { get; init; }

    /// <summary>
    /// Who the fact is about: <c>self</c>, <c>companion</c> or <c>other</c> (<c>extraction.v3</c>, ADR-0015). Checked
    /// only against a fact that reports <c>about</c>, so prompts before v3 are not penalized.
    /// </summary>
    [JsonPropertyName("about")]
    [JsonConverter(typeof(StringOrArrayConverter))]
    public IReadOnlyList<string>? About { get; init; }

    /// <summary>The relation of the person the fact is about (<c>partner</c>, <c>child</c>), as aliases (word rule of <see cref="Subject"/>).</summary>
    [JsonPropertyName("about_relation")]
    [JsonConverter(typeof(StringOrArrayConverter))]
    public IReadOnlyList<string>? AboutRelation { get; init; }

    /// <summary>A one-line description for reports.</summary>
    public override string ToString()
    {
        static string Show(IReadOnlyList<string>? values) => values is null ? "*" : string.Join("|", values);
        var expires = Expires switch { true => " (expires)", false => " (no expiry)", _ => string.Empty };
        var not = SubjectNot is null ? string.Empty : $" (subject not {Show(SubjectNot)})";
        var about = About is null && AboutRelation is null ? string.Empty : $" (about {Show(About)} {Show(AboutRelation)})";
        return $"{Show(Type)}: {Show(Subject)} {Show(Predicate)} {Show(Value)}{expires}{not}{about}";
    }
}

/// <summary>Reads <c>"x"</c> as <c>["x"]</c>.</summary>
internal sealed class StringOrArrayConverter : JsonConverter<IReadOnlyList<string>>
{
    public override IReadOnlyList<string>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return null;
            case JsonTokenType.String:
                return [reader.GetString()!];
            case JsonTokenType.StartArray:
                var list = new List<string>();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    list.Add(reader.TokenType == JsonTokenType.String
                        ? reader.GetString()!
                        : throw new JsonException("Expected a string in the array."));
                }

                return list;
            default:
                throw new JsonException("Expected a string or an array of strings.");
        }
    }

    public override void Write(Utf8JsonWriter writer, IReadOnlyList<string> value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var item in value)
        {
            writer.WriteStringValue(item);
        }

        writer.WriteEndArray();
    }
}

/// <summary>Loads and validates the golden set.</summary>
internal static class GoldenSet
{
    /// <summary>"Today" of every case that names none: fixed, so expiry dates are reproducible.</summary>
    public static readonly DateOnly DefaultToday = new(2026, 11, 6);

    public static readonly IReadOnlyList<string> Kinds = ["chat", "review", "support_note"];

    /// <summary>Who a fact is about (<c>memory_fact.about</c>).</summary>
    public static readonly IReadOnlyList<string> AboutValues = ["self", "companion", "other"];

    /// <summary>The travel pack's golden set (T3c.3).</summary>
    public static string TravelDirectory => Path.Combine(AppContext.BaseDirectory, "golden", "extraction-travel");

    /// <summary>The travel hold-out set: never used while tuning a prompt (see its README).</summary>
    public static string TravelHoldoutDirectory => Path.Combine(AppContext.BaseDirectory, "golden", "extraction-travel-holdout");

    private static readonly JsonSerializerOptions Json = new()
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    /// <summary>The golden directory next to the executable (copied from <c>tests/Memorith.Evaluation/golden</c>).</summary>
    public static string DefaultDirectory => Path.Combine(AppContext.BaseDirectory, "golden", "extraction");

    /// <summary>
    /// The golden set of vertical pack <paramref name="pack"/>: <c>golden/extraction</c> for retail,
    /// <c>golden/extraction-{pack}</c> otherwise; with <paramref name="holdout"/>, its hold-out set
    /// (<c>golden/extraction-{pack}-holdout</c>), which is run only for a final report, never while tuning a prompt.
    /// </summary>
    public static string DirectoryFor(string pack, bool holdout)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pack);
        var name = string.Equals(pack, "retail", StringComparison.Ordinal) ? "extraction" : $"extraction-{pack}";
        return Path.Combine(AppContext.BaseDirectory, "golden", holdout ? $"{name}-holdout" : name);
    }

    /// <summary>
    /// Loads every case of every <c>*.json</c> file in <paramref name="directory"/>, keeping those whose file name
    /// (without extension) or id matches <paramref name="filter"/> (a glob with <c>*</c> and <c>?</c>; null keeps all).
    /// </summary>
    /// <exception cref="InvalidDataException">A file is malformed or a case is invalid.</exception>
    public static IReadOnlyList<GoldenCase> Load(string directory, string? filter = null)
    {
        var files = Directory.GetFiles(directory, "*.json").Order(StringComparer.Ordinal).ToList();
        if (files.Count == 0)
        {
            throw new InvalidDataException($"No golden files in {directory}.");
        }

        var glob = filter is null ? null : Glob(filter);
        var all = new List<GoldenCase>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            GoldenFile? parsed;
            try
            {
                parsed = JsonSerializer.Deserialize<GoldenFile>(File.ReadAllText(file), Json);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException($"{Path.GetFileName(file)}: {ex.Message}", ex);
            }

            var name = Path.GetFileNameWithoutExtension(file);
            foreach (var @case in parsed?.Cases ?? [])
            {
                var problem = Validate(@case);
                if (problem is not null)
                {
                    throw new InvalidDataException($"{Path.GetFileName(file)}, case '{@case.Id}': {problem}");
                }

                if (!ids.Add(@case.Id))
                {
                    throw new InvalidDataException($"{Path.GetFileName(file)}: duplicate case id '{@case.Id}'.");
                }

                if (glob is null || glob.IsMatch(name) || glob.IsMatch(@case.Id))
                {
                    all.Add(@case);
                }
            }
        }

        return all;
    }

    /// <summary>Null when the case is well-formed, otherwise what is wrong.</summary>
    internal static string? Validate(GoldenCase c)
    {
        if (string.IsNullOrWhiteSpace(c.Id))
        {
            return "missing id";
        }

        if (c.Texts.Count == 0 || c.Texts.Any(t => string.IsNullOrWhiteSpace(t.Text)))
        {
            return "needs at least one non-empty text";
        }

        if (c.Texts.FirstOrDefault(t => !Kinds.Contains(t.Kind)) is { } bad)
        {
            return $"unknown text kind '{bad.Kind}' (use {string.Join(", ", Kinds)})";
        }

        if (c.Tags.Count == 0)
        {
            return "needs at least one tag";
        }

        var existingIds = c.Existing.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        if (existingIds.Count != c.Existing.Count)
        {
            return "existing fact ids must be unique";
        }

        if (c.Removed.FirstOrDefault(r => !existingIds.Contains(r)) is { } missing)
        {
            return $"removed id '{missing}' is not an existing fact";
        }

        foreach (var pattern in c.Absent)
        {
            try
            {
                _ = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
            }
            catch (ArgumentException ex)
            {
                return $"absent pattern '{pattern}' is not a valid regex: {ex.Message}";
            }
        }

        if (c.Expected.Concat(c.Optional).Concat(c.Forbidden).Any(s => s.Type is null && s.Subject is null && s.Predicate is null && s.Value is null))
        {
            return "an expected, optional or forbidden fact needs at least one field";
        }

        var abouts = c.Expected.Concat(c.Optional).Concat(c.Forbidden).SelectMany(s => s.About ?? [])
            .Concat(c.Existing.Select(e => e.About).OfType<string>());
        if (abouts.FirstOrDefault(a => !AboutValues.Contains(a)) is { } badAbout)
        {
            return $"unknown about '{badAbout}' (use {string.Join(", ", AboutValues)})";
        }

        if (c.Forbidden.FirstOrDefault(f => c.Expected.Any(e => Overlaps(e, f))) is { } clash)
        {
            return $"forbidden spec '{clash}' has the same predicate and value alternatives as an expected one";
        }

        return null;
    }

    /// <summary>A cheap contradiction check: both specs name a common predicate and a common value alternative.</summary>
    private static bool Overlaps(FactSpec expected, FactSpec forbidden) =>
        expected.Predicate is not null && forbidden.Predicate is not null && expected.Value is not null && forbidden.Value is not null
        && expected.Predicate.Intersect(forbidden.Predicate, StringComparer.OrdinalIgnoreCase).Any()
        && expected.Value.Intersect(forbidden.Value, StringComparer.OrdinalIgnoreCase).Any()
        && forbidden.SubjectNot is null
        && (expected.About is null || forbidden.About is null || expected.About.Intersect(forbidden.About, StringComparer.OrdinalIgnoreCase).Any());

    private static Regex Glob(string pattern) =>
        new("^" + Regex.Escape(pattern).Replace(@"\*", ".*", StringComparison.Ordinal).Replace(@"\?", ".", StringComparison.Ordinal) + "$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
