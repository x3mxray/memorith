using System.Collections.Frozen;

namespace Memorith.Core.Verticals;

/// <summary>
/// What a fact predicate means to the code (architecture §4.1, ADR-0015). Predicate names belong to the vertical
/// pack; code only knows these meanings.
/// </summary>
public enum PredicateSemantics
{
    /// <summary>The guest likes or wants the value (<c>prefers</c>, <c>likes</c>, <c>wants</c>): an affinity.</summary>
    Positive,

    /// <summary>The guest avoids the value (<c>avoids</c>, <c>dislikes</c>): an exclusion; the opposite of <see cref="Positive"/>.</summary>
    Negative,

    /// <summary>Single-valued (<c>is</c>): a new value for the same subject supersedes the old one.</summary>
    State,

    /// <summary>The guest already has or had it (<c>owns</c>, <c>visited</c>): the item counts as "already had".</summary>
    Experienced,

    /// <summary>Stored and embedded, with no other meaning to the code (retail <c>shops_for</c>).</summary>
    Neutral,
}

/// <summary>One predicate of a pack.</summary>
/// <param name="Name">The predicate as stored in <c>memory_fact.predicate</c> (normalized snake_case).</param>
/// <param name="Semantics">What it means to the code.</param>
/// <param name="Extract">
/// Whether the Extraction model may use it (the schema's predicate enum, from <c>extraction.v3</c>). False for a
/// predicate the code understands but that only arrives through the Memory API (retail <c>likes</c>).
/// </param>
public sealed record PredicateDefinition(string Name, PredicateSemantics Semantics, bool Extract = true);

/// <summary>
/// A pack's predicates and their <see cref="PredicateSemantics"/>. Lookups normalize the name (trimmed, lower case,
/// spaces and hyphens as underscores), like fact subjects; a predicate the pack does not list has no semantics and is
/// treated as <see cref="PredicateSemantics.Neutral"/>.
/// </summary>
public sealed class PredicateVocabulary
{
    private readonly FrozenDictionary<string, PredicateDefinition> _byName;

    public PredicateVocabulary(IEnumerable<PredicateDefinition> predicates)
    {
        ArgumentNullException.ThrowIfNull(predicates);
        var byName = new Dictionary<string, PredicateDefinition>(StringComparer.Ordinal);
        foreach (var predicate in predicates)
        {
            ArgumentNullException.ThrowIfNull(predicate);
            var name = Normalize(predicate.Name);
            if (name.Length == 0)
            {
                throw new ArgumentException("A predicate name must not be empty.", nameof(predicates));
            }

            if (!byName.TryAdd(name, predicate with { Name = name }))
            {
                throw new ArgumentException($"Predicate '{name}' is listed twice.", nameof(predicates));
            }
        }

        _byName = byName.ToFrozenDictionary(StringComparer.Ordinal);

        // Sorted, so anything built from the list (the extraction schema's enum) is byte-identical on every start.
        All = [.. _byName.Values.OrderBy(p => p.Name, StringComparer.Ordinal)];
        Extractable = [.. All.Where(p => p.Extract).Select(p => p.Name)];
    }

    /// <summary>A vocabulary with no predicates: every predicate is neutral.</summary>
    public static PredicateVocabulary Empty { get; } = new([]);

    /// <summary>Every predicate, sorted by name.</summary>
    public IReadOnlyList<PredicateDefinition> All { get; }

    /// <summary>The predicates the Extraction model may use, sorted by name.</summary>
    public IReadOnlyList<string> Extractable { get; }

    /// <summary>Whether the pack lists <paramref name="predicate"/>.</summary>
    public bool Contains(string predicate) => _byName.ContainsKey(Normalize(predicate));

    /// <summary>The meaning of <paramref name="predicate"/>; <see cref="PredicateSemantics.Neutral"/> when the pack does not list it.</summary>
    public PredicateSemantics SemanticsOf(string predicate) =>
        _byName.TryGetValue(Normalize(predicate), out var definition) ? definition.Semantics : PredicateSemantics.Neutral;

    public bool IsPositive(string predicate) => SemanticsOf(predicate) == PredicateSemantics.Positive;

    public bool IsNegative(string predicate) => SemanticsOf(predicate) == PredicateSemantics.Negative;

    /// <summary>True for a single-valued predicate: a new value for the same subject supersedes the old one.</summary>
    public bool IsSingleValued(string predicate) => SemanticsOf(predicate) == PredicateSemantics.State;

    public bool IsExperienced(string predicate) => SemanticsOf(predicate) == PredicateSemantics.Experienced;

    /// <summary>True for a positive and a negative predicate, e.g. <c>prefers</c> and <c>avoids</c>.</summary>
    public bool AreOpposite(string a, string b)
    {
        var left = SemanticsOf(a);
        var right = SemanticsOf(b);
        return (left == PredicateSemantics.Positive && right == PredicateSemantics.Negative)
            || (left == PredicateSemantics.Negative && right == PredicateSemantics.Positive);
    }

    /// <summary>Trimmed, lower case, spaces and hyphens as underscores.</summary>
    public static string Normalize(string? predicate) =>
        predicate is null ? string.Empty : predicate.Trim().ToLowerInvariant().Replace(' ', '_').Replace('-', '_');
}
