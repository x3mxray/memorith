using System.Globalization;
using Memorith.Core.Memory;
using Memorith.Core.Verticals;

namespace Memorith.Core.Recommendations;

/// <summary>
/// A pack fact rule that fired for this guest (architecture §5.1, T3c.5), with concrete values: part of
/// <see cref="ProfileFilters.Rules"/> and of <c>profile_hash</c>, so a changed fact gives a new cache key.
/// </summary>
/// <param name="RuleId">The pack rule's id.</param>
/// <param name="Effects">Its effects, each with the value to compare (the effect's own value, or the fact's).</param>
/// <param name="ExplanationKey">The explanation template key (the rule's, or <see cref="ExplanationTemplates.Rule"/>).</param>
/// <param name="Label">The rule's label (the explanation argument <c>label</c>).</param>
/// <param name="Value">The fact value that fired it (the explanation argument <c>value</c>).</param>
/// <param name="FactIds">The facts that fired it (shown in the playground and the inspector).</param>
public sealed record ProfileRule(
    string RuleId,
    IReadOnlyList<ProfileRuleEffect> Effects,
    string ExplanationKey,
    string Label,
    string? Value,
    IReadOnlyList<Guid> FactIds);

/// <summary>One effect of a fired rule, with a concrete value.</summary>
/// <param name="Attribute">The item attribute or promoted field; null for <see cref="FactRuleEffectType.ExcludeNamedItem"/>.</param>
/// <param name="Value">The value the attribute is compared with, or the item name/id to exclude.</param>
/// <param name="Kinds">The item kinds it applies to; empty for every kind.</param>
public sealed record ProfileRuleEffect(
    FactRuleEffectType Type,
    string? Attribute,
    string Value,
    AttributeComparison Comparison,
    double Weight,
    IReadOnlyList<string> Kinds)
{
    /// <summary>Whether the effect applies to an item of <paramref name="kind"/>.</summary>
    public bool AppliesTo(string? kind) =>
        Kinds.Count == 0 || (kind is not null && Kinds.Any(k => string.Equals(k, kind.Trim(), StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// Whether the item's attribute matches: <see cref="AttributeComparison.Contains"/> when any of its values equals
    /// <see cref="Value"/>, <see cref="AttributeComparison.Equal"/> when the attribute has exactly that one value
    /// (ignoring case). Promoted fields (<c>brand</c>, <c>category</c>, ...) match as in exclusions.
    /// </summary>
    public bool Matches(ProductSnapshot product)
    {
        ArgumentNullException.ThrowIfNull(product);
        if (string.IsNullOrWhiteSpace(Attribute))
        {
            return false;
        }

        if (ProductMatcher.IsPromotedField(Attribute) || Comparison == AttributeComparison.Contains)
        {
            return ProductMatcher.Match(product, Attribute, Value) is not null;
        }

        var values = product.AttributeValues(Attribute);
        return values.Count == 1 && ProductMatcher.Same(values[0], Value.AsSpan().Trim());
    }

    /// <summary>
    /// Whether the item is the one <see cref="Value"/> names (<see cref="FactRuleEffectType.ExcludeNamedItem"/>):
    /// its id, or its name as a whole phrase of the value ("bali 2025" names Bali).
    /// </summary>
    public bool Names(ProductSnapshot product)
    {
        ArgumentNullException.ThrowIfNull(product);
        var value = Value.Trim();
        return value.Length > 0
            && (string.Equals(product.Sku, value, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrWhiteSpace(product.Name) && PhraseMatcher.Contains(value, product.Name.Trim())));
    }
}

/// <summary>
/// Resolves the pack's fact rules against a guest's active facts (T3c.5): a rule fires for each fact that matches its
/// <see cref="FactRule.Match"/> when every <see cref="FactRule.Also"/> condition is met by some fact, once per value of
/// that fact. Pure and deterministic (rules in id order, facts in id order).
/// </summary>
public static class FactRuleResolver
{
    public static IReadOnlyList<ProfileRule> Resolve(IReadOnlyList<MemoryFact> facts, IReadOnlyList<FactRule> rules, PredicateVocabulary predicates)
    {
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(predicates);
        if (rules.Count == 0 || facts.Count == 0)
        {
            return [];
        }

        var ordered = facts.OrderBy(f => f.Id).ToList();
        var result = new List<ProfileRule>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rule in rules.OrderBy(r => r.Id, StringComparer.Ordinal))
        {
            var conditionFacts = new List<Guid>();
            var met = true;
            foreach (var condition in rule.Also)
            {
                var matching = ordered.Where(f => Matches(condition, f, predicates)).Select(f => f.Id).ToList();
                if (matching.Count == 0)
                {
                    met = false;
                    break;
                }

                conditionFacts.AddRange(matching);
            }

            if (!met)
            {
                continue;
            }

            foreach (var fact in ordered.Where(f => Matches(rule.Match, f, predicates)))
            {
                var values = GuestProfileComposer.ValuesOf(fact.Value);
                foreach (var value in values.Count > 0 ? values : [string.Empty])
                {
                    var effects = rule.Effects
                        .Select(e => new ProfileRuleEffect(e.Type, e.Attribute, (e.Value ?? value).Trim(), e.Comparison, e.Weight, e.Kinds))
                        .Where(e => e.Value.Length > 0)
                        .ToList();
                    var key = rule.Id + "\n" + string.Join("\n", effects.Select(e => $"{e.Type}\t{e.Attribute}\t{e.Value.ToUpperInvariant()}"));
                    if (effects.Count > 0 && seen.Add(key))
                    {
                        result.Add(new ProfileRule(
                            rule.Id,
                            effects,
                            rule.ExplanationKey ?? ExplanationTemplates.Rule,
                            rule.Label ?? rule.Id,
                            value.Length > 0 ? value : null,
                            [.. new[] { fact.Id }.Concat(conditionFacts).Distinct()]));
                    }
                }
            }
        }

        return result;
    }

    /// <summary>Whether <paramref name="fact"/> meets <paramref name="match"/> (every set part).</summary>
    public static bool Matches(FactRuleMatch match, MemoryFact fact, PredicateVocabulary predicates)
    {
        ArgumentNullException.ThrowIfNull(match);
        ArgumentNullException.ThrowIfNull(fact);
        ArgumentNullException.ThrowIfNull(predicates);
        if (!string.Equals(PredicateVocabulary.Normalize(fact.Subject), match.Subject, StringComparison.Ordinal)
            || (match.Predicate is { } predicate && !string.Equals(PredicateVocabulary.Normalize(fact.Predicate), predicate, StringComparison.Ordinal))
            || (match.Semantics is { } semantics && predicates.SemanticsOf(fact.Predicate) != semantics)
            || (match.About is { } about && fact.About != about))
        {
            return false;
        }

        var values = GuestProfileComposer.ValuesOf(fact.Value);
        if (match.Values.Count > 0
            && !values.Any(v => match.Values.Any(m => string.Equals(v.Trim(), m, StringComparison.OrdinalIgnoreCase) || PhraseMatcher.Contains(v, m))))
        {
            return false;
        }

        if (match.AtMost is null && match.AtLeast is null)
        {
            return true;
        }

        return ReadNumber(string.Join(' ', values), match.Unit) is { } number
            && (match.AtMost is not { } most || number <= most)
            && (match.AtLeast is not { } least || number >= least);
    }

    /// <summary>
    /// The first number in <paramref name="text"/>; with <see cref="FactRuleUnits.Hours"/> a following unit word
    /// converts it to hours (<c>90 min</c> → 1.5, <c>2 days</c> → 48; a bare number or <c>h</c>/<c>hours</c> stays).
    /// Null when the text has no number.
    /// </summary>
    public static double? ReadNumber(string text, string? unit)
    {
        ArgumentNullException.ThrowIfNull(text);
        var i = 0;
        while (i < text.Length && !char.IsAsciiDigit(text[i]))
        {
            i++;
        }

        if (i == text.Length)
        {
            return null;
        }

        var start = i;
        while (i < text.Length && (char.IsAsciiDigit(text[i]) || (text[i] is '.' or ',' && i + 1 < text.Length && char.IsAsciiDigit(text[i + 1]))))
        {
            i++;
        }

        if (!double.TryParse(text[start..i].Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
        {
            return null;
        }

        if (!string.Equals(unit, FactRuleUnits.Hours, StringComparison.OrdinalIgnoreCase))
        {
            return number;
        }

        while (i < text.Length && char.IsWhiteSpace(text[i]))
        {
            i++;
        }

        var wordStart = i;
        while (i < text.Length && char.IsLetter(text[i]))
        {
            i++;
        }

        var word = text[wordStart..i].ToLowerInvariant();
        return word switch
        {
            _ when word.StartsWith("min", StringComparison.Ordinal) => number / 60,
            _ when word.StartsWith("day", StringComparison.Ordinal) || word == "d" => number * 24,
            _ when word.StartsWith("week", StringComparison.Ordinal) || word == "w" => number * 24 * 7,
            _ => number,
        };
    }
}
