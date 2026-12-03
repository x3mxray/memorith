using System.Globalization;
using System.Text.RegularExpressions;

namespace Memorith.Evaluation.Extraction;

/// <summary>A fact as it ended up in the memory, in plain strings (the JSON value unwrapped).</summary>
/// <param name="Type">The fact type (<c>preference</c>, ...).</param>
/// <param name="Subject">The subject.</param>
/// <param name="Predicate">The predicate.</param>
/// <param name="Value">The value as text.</param>
/// <param name="Text">The fact sentence.</param>
/// <param name="Expires">Whether it carries an expiry.</param>
/// <param name="About">Who the fact is about (<c>self</c>, <c>companion</c>, <c>other</c>), or null when the prompt does not report it (before <c>extraction.v3</c>).</param>
/// <param name="AboutRelation">The relation of that person (<c>partner</c>, <c>child</c>), if any.</param>
internal sealed record ActualFact(
    string Type, string Subject, string Predicate, string Value, string Text, bool Expires, string? About = null, string? AboutRelation = null)
{
    public override string ToString() =>
        $"{Type}: {Subject} {Predicate} {Value}{(Expires ? " (expires)" : string.Empty)}" +
        (About is null || (About == "self" && AboutRelation is null) ? string.Empty : $" (about {About}{(AboutRelation is null ? string.Empty : " " + AboutRelation)})");
}

/// <summary>What one case scored.</summary>
/// <param name="TruePositives">Expected facts found plus expected removals done.</param>
/// <param name="FalsePositives">Spurious and duplicate added facts plus wrong removals.</param>
/// <param name="FalseNegatives">Expected facts missing plus expected removals not done.</param>
/// <param name="Duplicates">Added facts that matched an expected fact already matched by another one.</param>
/// <param name="Violations">Added facts matching an <c>absent</c> pattern or a <c>forbidden</c> spec (also false positives).</param>
/// <param name="Missing">Descriptions of the false negatives.</param>
/// <param name="Spurious">Descriptions of the false positives.</param>
/// <param name="ViolationDetails">Descriptions of the violations.</param>
internal sealed record CaseScore(
    int TruePositives,
    int FalsePositives,
    int FalseNegatives,
    int Duplicates,
    int Violations,
    IReadOnlyList<string> Missing,
    IReadOnlyList<string> Spurious,
    IReadOnlyList<string> ViolationDetails)
{
    /// <summary>Everything right: nothing missing, nothing extra.</summary>
    public bool Perfect => FalsePositives == 0 && FalseNegatives == 0;
}

/// <summary>Micro-averaged precision, recall and F1 over a set of cases.</summary>
internal sealed record Metrics(int Cases, int TruePositives, int FalsePositives, int FalseNegatives, int Duplicates, int Violations, int Perfect)
{
    /// <summary>1 when nothing was predicted (no false positive possible).</summary>
    public double Precision => TruePositives + FalsePositives == 0 ? 1 : (double)TruePositives / (TruePositives + FalsePositives);

    /// <summary>1 when nothing was expected.</summary>
    public double Recall => TruePositives + FalseNegatives == 0 ? 1 : (double)TruePositives / (TruePositives + FalseNegatives);

    public double F1 => Precision + Recall == 0 ? 0 : 2 * Precision * Recall / (Precision + Recall);

    public static Metrics Of(IEnumerable<CaseScore> scores)
    {
        var list = scores.ToList();
        return new Metrics(
            list.Count,
            list.Sum(s => s.TruePositives),
            list.Sum(s => s.FalsePositives),
            list.Sum(s => s.FalseNegatives),
            list.Sum(s => s.Duplicates),
            list.Sum(s => s.Violations),
            list.Count(s => s.Perfect));
    }
}

/// <summary>
/// Scores one case: matches the added facts to the expected ones (maximum bipartite matching, so the order of the
/// facts never matters), checks removals and the <c>absent</c> patterns. Pure; unit-tested without a model.
/// </summary>
/// <remarks>
/// Counting:
/// <list type="bullet">
/// <item>An expected fact matched by an added fact: TP. Not matched: FN.</item>
/// <item>An added fact matched to no expected fact: ignored if it matches an <c>optional</c> spec, a duplicate (FP)
/// if it matches an expected fact that another added fact already took, otherwise spurious (FP).</item>
/// <item>An existing fact listed in <c>removed</c> that is no longer active: TP; still active: FN. An existing fact
/// not listed that was removed: FP.</item>
/// <item>An added fact matching an <c>absent</c> pattern or a <c>forbidden</c> spec is a violation. It is an FP
/// unless it matched an expected fact (a contradictory golden case).</item>
/// </list>
/// </remarks>
internal static partial class ExtractionScorer
{
    public static CaseScore Score(GoldenCase golden, IReadOnlyList<ActualFact> added, IReadOnlyCollection<string> removedIds)
    {
        ArgumentNullException.ThrowIfNull(golden);
        ArgumentNullException.ThrowIfNull(added);
        ArgumentNullException.ThrowIfNull(removedIds);

        var expected = golden.Expected;
        var assignment = MaximumMatching(expected, added);
        var matchedActual = assignment.Where(a => a >= 0).ToHashSet();

        int tp = 0, fp = 0, fn = 0, duplicates = 0;
        var missing = new List<string>();
        var spurious = new List<string>();
        for (var e = 0; e < expected.Count; e++)
        {
            if (assignment[e] >= 0)
            {
                tp++;
            }
            else
            {
                fn++;
                missing.Add(expected[e].ToString());
            }
        }

        var absent = golden.Absent.Select(p => new Regex(p, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100))).ToList();
        var violations = new List<string>();
        for (var a = 0; a < added.Count; a++)
        {
            var fact = added[a];
            var violates = absent.Any(r => r.IsMatch(fact.Subject) || r.IsMatch(fact.Predicate) || r.IsMatch(fact.Value) || r.IsMatch(fact.Text))
                || golden.Forbidden.Any(s => Matches(s, fact));
            if (violates)
            {
                violations.Add($"{fact} \"{fact.Text}\"");
            }

            if (matchedActual.Contains(a))
            {
                continue;
            }

            if (!violates && golden.Optional.Any(s => Matches(s, fact)))
            {
                // Borderline but acceptable: neither right nor wrong.
            }
            else if (expected.Any(s => Matches(s, fact)))
            {
                duplicates++;
                fp++;
                spurious.Add($"duplicate: {fact} \"{fact.Text}\"");
            }
            else
            {
                fp++;
                spurious.Add($"{fact} \"{fact.Text}\"");
            }
        }

        var shouldGo = golden.Removed.ToHashSet(StringComparer.Ordinal);
        foreach (var existing in golden.Existing)
        {
            var gone = removedIds.Contains(existing.Id);
            if (shouldGo.Contains(existing.Id))
            {
                if (gone)
                {
                    tp++;
                }
                else
                {
                    fn++;
                    missing.Add($"removal of {existing.Id} ({existing.Subject} {existing.Predicate} {existing.Value})");
                }
            }
            else if (gone)
            {
                fp++;
                spurious.Add($"wrongly removed {existing.Id} ({existing.Subject} {existing.Predicate} {existing.Value})");
            }
        }

        return new CaseScore(tp, fp, fn, duplicates, violations.Count, missing, spurious, violations);
    }

    /// <summary>Whether <paramref name="fact"/> satisfies <paramref name="spec"/> (see <see cref="FactSpec"/> for the rules).</summary>
    public static bool Matches(FactSpec spec, ActualFact fact)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(fact);

        if (spec.Type is not null && !spec.Type.Any(t => SameKey(t, fact.Type)))
        {
            return false;
        }

        if (spec.Predicate is not null && !spec.Predicate.Any(p => SameKey(p, fact.Predicate) || PositiveIs(p, fact.Predicate)))
        {
            return false;
        }

        // A fact about someone else names that person by its relation (extraction.v3: "fragrance_note prefers rose,
        // about other wife"); for the subject rules that is the same as a subject scoped to the person
        // ("wife_fragrance_note"), which the retail set's subject / subject_not specs were written for.
        var subjectWords = Words(fact.Subject);
        if (fact.About is not null && !SameKey(fact.About, "self"))
        {
            subjectWords.UnionWith(Words(fact.AboutRelation));
        }

        if (spec.Subject is not null && !spec.Subject.Any(alias => Words(alias) is { Count: > 0 } words && words.IsSubsetOf(subjectWords)))
        {
            return false;
        }

        if (spec.SubjectNot is not null && spec.SubjectNot.Any(alias => Words(alias) is { Count: > 0 } words && words.IsSubsetOf(subjectWords)))
        {
            return false;
        }

        if (spec.Value is not null)
        {
            var words = Words(fact.Value);
            words.UnionWith(Words(fact.Subject));
            if (!spec.Value.Any(alternative => Words(alternative) is { Count: > 0 } wanted && wanted.IsSubsetOf(words)))
            {
                return false;
            }
        }

        if (spec.Expires is not null && spec.Expires != fact.Expires)
        {
            return false;
        }

        // Who the fact is about is checked only when the fact reports it (extraction.v3 and later).
        if (fact.About is null)
        {
            return true;
        }

        if (spec.About is not null && !spec.About.Any(a => SameKey(a, fact.About)))
        {
            return false;
        }

        var relation = Words(fact.AboutRelation);
        return spec.AboutRelation is null
            || spec.AboutRelation.Any(alias => Words(alias) is { Count: > 0 } words && words.IsSubsetOf(relation));
    }

    /// <summary>
    /// Lower-case words (runs of letters and digits; <c>_</c> and punctuation separate them), with a trailing English
    /// plural <c>s</c> dropped from Latin words longer than three letters (<c>notes</c> → <c>note</c>, not <c>dress</c>).
    /// </summary>
    public static HashSet<string> Words(string? text)
    {
        var words = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(text))
        {
            return words;
        }

        foreach (Match match in WordPattern().Matches(text.ToLower(CultureInfo.InvariantCulture)))
        {
            var word = match.Value;
            if (word.Length > 3 && word[^1] == 's' && word[^2] != 's' && word[^2] is >= 'a' and <= 'z')
            {
                word = word[..^1];
            }

            words.Add(word);
        }

        return words;
    }

    /// <summary>
    /// <c>is</c> states a positive attribute (<c>camera_system is sony</c>, <c>signature_scent is baccarat rouge</c>),
    /// so it satisfies a <c>prefers</c> or <c>owns</c> spec. It never satisfies <c>avoids</c>, <c>wants</c> or
    /// <c>shops_for</c>, whose meaning it cannot carry.
    /// </summary>
    private static bool PositiveIs(string specPredicate, string actualPredicate) =>
        SameKey(actualPredicate, "is") && (SameKey(specPredicate, "prefers") || SameKey(specPredicate, "owns"));

    private static bool SameKey(string a, string b) =>
        string.Equals(Key(a), Key(b), StringComparison.Ordinal);

    private static string Key(string s) => string.Join('_', WordPattern().Matches(s.ToLower(CultureInfo.InvariantCulture)).Select(m => m.Value));

    /// <summary>For each expected spec, the index of the added fact it is matched to, or -1 (Kuhn's augmenting paths).</summary>
    internal static int[] MaximumMatching(IReadOnlyList<FactSpec> expected, IReadOnlyList<ActualFact> actual)
    {
        var edges = expected.Select(s => Enumerable.Range(0, actual.Count).Where(a => Matches(s, actual[a])).ToList()).ToList();
        var actualOwner = Enumerable.Repeat(-1, actual.Count).ToArray();
        for (var e = 0; e < expected.Count; e++)
        {
            TryAugment(e, edges, actualOwner, new bool[actual.Count]);
        }

        var result = Enumerable.Repeat(-1, expected.Count).ToArray();
        for (var a = 0; a < actual.Count; a++)
        {
            if (actualOwner[a] >= 0)
            {
                result[actualOwner[a]] = a;
            }
        }

        return result;
    }

    private static bool TryAugment(int e, List<List<int>> edges, int[] actualOwner, bool[] seen)
    {
        foreach (var a in edges[e])
        {
            if (seen[a])
            {
                continue;
            }

            seen[a] = true;
            if (actualOwner[a] < 0 || TryAugment(actualOwner[a], edges, actualOwner, seen))
            {
                actualOwner[a] = e;
                return true;
            }
        }

        return false;
    }

    [GeneratedRegex(@"[\p{L}\p{M}\p{N}]+", RegexOptions.CultureInvariant)]
    private static partial Regex WordPattern();
}
