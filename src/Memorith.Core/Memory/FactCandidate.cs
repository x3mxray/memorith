using System.Globalization;
using System.Text;
using Memorith.Core.Verticals;

namespace Memorith.Core.Memory;

/// <summary>
/// A fact proposed to the write cycle, before the ADD / UPDATE / DELETE / no-change decision: extracted from
/// text by the <c>Extraction</c> role, or given explicitly through the Memory API. <see cref="Value"/> is a JSON
/// document. Build it with <see cref="Create"/>, which normalizes the subject and predicate so equal facts
/// compare equal.
/// </summary>
/// <param name="Type">What kind of statement it is.</param>
/// <param name="Subject">Normalized subject (<c>snake_case</c>, lower case), e.g. <c>shoe_size</c>.</param>
/// <param name="Predicate">Normalized predicate, e.g. <c>is</c>, <c>prefers</c>, <c>avoids</c>.</param>
/// <param name="Value">The value as a JSON document.</param>
/// <param name="Text">The fact in natural language; this is what is embedded.</param>
/// <param name="Confidence">0.0–1.0.</param>
/// <param name="ExpiresAt">When a time-bound intent stops holding.</param>
/// <param name="Retracts">
/// True when the evidence says a fact <em>no longer</em> holds ("I don't wear Nike any more"): the matching active
/// fact is deleted and nothing new is added.
/// </param>
/// <param name="SignalIds">The signals that are the evidence (empty for explicit facts).</param>
public sealed record FactCandidate(
    FactType Type,
    string Subject,
    string Predicate,
    string Value,
    string Text,
    double Confidence,
    DateTimeOffset? ExpiresAt,
    bool Retracts,
    IReadOnlyList<Guid> SignalIds)
{
    /// <summary>
    /// Who the fact is about (<c>memory_fact.about</c>): the guest, a companion, or someone else. Part of the fact's
    /// identity: "I am vegan" and "my husband is vegetarian" are both <c>diet is ...</c> but different facts.
    /// </summary>
    public FactAbout About { get; init; } = FactAbout.Self;

    /// <summary>The relation of the person the fact is about (<c>partner</c>, <c>child</c>); always null for the guest.</summary>
    public string? AboutRelation { get; init; }

    /// <summary>Longest relation stored (<c>memory_fact.about_relation</c>).</summary>
    public const int MaxAboutRelationLength = 64;

    /// <summary>A copy about <paramref name="about"/>, with the relation trimmed, lower case and dropped for the guest.</summary>
    public FactCandidate WithAbout(FactAbout about, string? relation) => this with
    {
        About = about,
        AboutRelation = about == FactAbout.Self || string.IsNullOrWhiteSpace(relation)
            ? null
            : Truncate(relation.Trim().ToLower(CultureInfo.InvariantCulture), MaxAboutRelationLength),
    };

    /// <summary>
    /// Whether <paramref name="fact"/> is about the same person as this candidate: the same <see cref="About"/>, and
    /// for someone other than the guest, the same relation when both name one ("partner" and an unnamed companion
    /// may be the same person; "son" and "daughter" are not).
    /// </summary>
    public bool SameAbout(MemoryFact fact)
    {
        ArgumentNullException.ThrowIfNull(fact);
        if (fact.About != About)
        {
            return false;
        }

        return About == FactAbout.Self
            || fact.AboutRelation is null
            || AboutRelation is null
            || string.Equals(fact.AboutRelation, AboutRelation, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Longest subject stored (<c>memory_fact.subject</c>).</summary>
    public const int MaxSubjectLength = 128;

    /// <summary>Longest predicate stored (<c>memory_fact.predicate</c>).</summary>
    public const int MaxPredicateLength = 64;

    /// <summary>Longest text stored (<c>memory_fact.text</c>).</summary>
    public const int MaxTextLength = 1024;

    /// <summary>A candidate with its subject and predicate normalized and its text trimmed to the column size.</summary>
    public static FactCandidate Create(
        FactType type,
        string subject,
        string predicate,
        string value,
        string text,
        double confidence,
        DateTimeOffset? expiresAt = null,
        bool retracts = false,
        IReadOnlyList<Guid>? signalIds = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        var trimmed = text.Trim();
        return new FactCandidate(
            type,
            Truncate(NormalizeKey(subject), MaxSubjectLength),
            Truncate(NormalizeKey(predicate), MaxPredicateLength),
            value,
            Truncate(trimmed, MaxTextLength),
            Math.Clamp(double.IsNaN(confidence) ? 0 : confidence, 0, 1),
            expiresAt,
            retracts,
            signalIds ?? []);
    }

    /// <summary>
    /// Lower case, trimmed, with spaces and hyphens as underscores: "Shoe Size" and "shoe-size" both become
    /// <c>shoe_size</c>, so the rules can match keys exactly.
    /// </summary>
    public static string NormalizeKey(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var builder = new StringBuilder(key.Length);
        var underscore = false;
        foreach (var c in key.Trim().ToLower(CultureInfo.InvariantCulture))
        {
            if (c is ' ' or '-' or '_' || char.IsWhiteSpace(c))
            {
                if (!underscore && builder.Length > 0)
                {
                    builder.Append('_');
                    underscore = true;
                }

                continue;
            }

            builder.Append(c);
            underscore = false;
        }

        var result = builder.ToString().TrimEnd('_');
        return result.Length == 0 ? throw new ArgumentException("A key needs at least one letter or digit.", nameof(key)) : result;
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}
