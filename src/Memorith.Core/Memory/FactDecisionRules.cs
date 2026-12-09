using System.Text.Json;
using Memorith.Core.Verticals;

namespace Memorith.Core.Memory;

/// <summary>What the write cycle does with one candidate (architecture §4.3 step 6, ADR-0010).</summary>
public enum FactAction
{
    /// <summary>Store the candidate as a new active fact.</summary>
    Add,

    /// <summary>The candidate replaces <see cref="FactDecision.Target"/>, which is superseded (<c>valid_to</c> set).</summary>
    Update,

    /// <summary>
    /// <see cref="FactDecision.Target"/> is contradicted and erased. The candidate itself is added too unless it is
    /// a retraction (<see cref="FactDecision.AddsCandidate"/>).
    /// </summary>
    Delete,

    /// <summary>The candidate says nothing new; <see cref="FactDecision.Target"/> may be reinforced.</summary>
    None,

    /// <summary>The rules cannot tell; the <c>Consolidation</c> role decides between <see cref="FactDecision.Neighbours"/>.</summary>
    Ambiguous,
}

/// <summary>An active fact found near a candidate by vector search, with its cosine similarity (1 = same direction).</summary>
public sealed record SimilarFact(MemoryFact Fact, double Score);

/// <summary>The decision for one candidate.</summary>
/// <param name="Action">What to do.</param>
/// <param name="Target">The existing fact acted on (UPDATE, DELETE, no change); null for ADD and ambiguous.</param>
/// <param name="Reason">Short machine-readable reason, for telemetry and logs (e.g. <c>exact_match</c>).</param>
/// <param name="Neighbours">For <see cref="FactAction.Ambiguous"/>: the similar active facts to decide between.</param>
public sealed record FactDecision(FactAction Action, MemoryFact? Target, string Reason, IReadOnlyList<MemoryFact> Neighbours)
{
    /// <summary>Whether applying the decision stores the candidate as a new fact.</summary>
    public bool AddsCandidate(FactCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        return Action switch
        {
            FactAction.Add or FactAction.Update => true,
            FactAction.Delete => !candidate.Retracts,
            _ => false,
        };
    }

    internal static FactDecision Of(FactAction action, MemoryFact? target, string reason) => new(action, target, reason, []);
}

/// <summary>Similarity thresholds of the rules.</summary>
/// <param name="Duplicate">At or above this, a candidate is the same fact said differently: no change.</param>
/// <param name="Ambiguous">At or above this (and below <paramref name="Duplicate"/>), the LLM decides.</param>
public sealed record FactSimilarityThresholds(double Duplicate = 0.95, double Ambiguous = 0.80);

/// <summary>
/// The rule-based part of the write cycle: decides ADD / UPDATE / DELETE / no change for a candidate against the
/// guest's active facts, and marks the cases the rules cannot settle as <see cref="FactAction.Ambiguous"/> (only
/// those go to the <c>Consolidation</c> role). Pure and deterministic; shared by the extraction write cycle and
/// explicit facts from the Memory API.
/// </summary>
/// <remarks>
/// Rules, in order:
/// <list type="number">
/// <item>Same subject, predicate and value: no change (a retraction deletes it instead).</item>
/// <item>A retraction with no exact match: ambiguous if something similar exists, otherwise nothing to do.</item>
/// <item>Same subject and value with the opposite predicate (a positive one such as <c>prefers</c> vs a negative one
/// such as <c>avoids</c>): contradiction, DELETE the old fact.</item>
/// <item>Same subject and a single-valued (state) predicate such as <c>is</c> with a different value: UPDATE (supersede).</item>
/// <item>A vector neighbour at or above the duplicate threshold: no change.</item>
/// <item>A vector neighbour at or above the ambiguous threshold: ambiguous.</item>
/// <item>Otherwise: ADD.</item>
/// </list>
/// Every rule compares only facts about the same person (<see cref="FactCandidate.SameAbout"/>): a fact about a
/// companion never updates, contradicts or duplicates one about the guest, and vector neighbours about someone else
/// are ignored.
/// What a predicate means comes from the tenant's vertical pack (<see cref="PredicateVocabulary"/>); the rules know
/// only the meanings (<see cref="PredicateSemantics"/>), never the names.
/// </remarks>
public static class FactDecisionRules
{
    /// <summary>The reason of a decision <see cref="KeepNewer"/> turned into no change: the guest's fact is newer than the candidate.</summary>
    public const string OlderEvidence = "older_evidence";

    public static FactDecision Decide(
        FactCandidate candidate,
        IReadOnlyCollection<MemoryFact> active,
        IReadOnlyList<SimilarFact> similar,
        FactSimilarityThresholds thresholds,
        PredicateVocabulary predicates)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(active);
        ArgumentNullException.ThrowIfNull(similar);
        ArgumentNullException.ThrowIfNull(thresholds);
        ArgumentNullException.ThrowIfNull(predicates);

        // Only facts about the same person compete: the guest's diet and a companion's diet are different facts.
        var live = active.Where(f => f.Status == FactStatus.Active && candidate.SameAbout(f)).ToList();
        var sameSubject = live.Where(f => string.Equals(f.Subject, candidate.Subject, StringComparison.Ordinal)).ToList();

        // 1. The same fact again.
        var exact = sameSubject.FirstOrDefault(f =>
            string.Equals(f.Predicate, candidate.Predicate, StringComparison.Ordinal) && SameValue(f.Value, candidate.Value));
        if (exact is not null)
        {
            return candidate.Retracts
                ? FactDecision.Of(FactAction.Delete, exact, "retraction")
                : FactDecision.Of(FactAction.None, exact, "exact_match");
        }

        var liveIds = live.Select(f => f.Id).ToHashSet();
        var neighbours = similar
            .Where(s => liveIds.Contains(s.Fact.Id) && s.Score >= thresholds.Ambiguous)
            .OrderByDescending(s => s.Score)
            .Select(s => live.First(f => f.Id == s.Fact.Id))
            .ToList();

        // 2. "No longer ..." without an exact match: only the LLM can say which fact it means, if any.
        if (candidate.Retracts)
        {
            return neighbours.Count > 0
                ? new FactDecision(FactAction.Ambiguous, null, "retraction_similar", neighbours)
                : FactDecision.Of(FactAction.None, null, "retraction_no_match");
        }

        // 3. Opposite polarity on the same subject and value: the newer statement wins.
        var opposite = sameSubject.FirstOrDefault(f => predicates.AreOpposite(f.Predicate, candidate.Predicate) && SameValue(f.Value, candidate.Value));
        if (opposite is not null)
        {
            return FactDecision.Of(FactAction.Delete, opposite, "contradiction");
        }

        // 4. A single-valued attribute changed.
        if (predicates.IsSingleValued(candidate.Predicate)
            && sameSubject.FirstOrDefault(f => string.Equals(f.Predicate, candidate.Predicate, StringComparison.Ordinal)) is { } previous)
        {
            return FactDecision.Of(FactAction.Update, previous, "new_value");
        }

        // 5. and 6. Semantic neighbours.
        var best = similar.Where(s => liveIds.Contains(s.Fact.Id)).OrderByDescending(s => s.Score).FirstOrDefault();
        if (best is not null && best.Score >= thresholds.Duplicate && best.Fact.Type == candidate.Type)
        {
            return FactDecision.Of(FactAction.None, live.First(f => f.Id == best.Fact.Id), "near_duplicate");
        }

        if (neighbours.Count > 0)
        {
            return new FactDecision(FactAction.Ambiguous, null, "similar", neighbours);
        }

        // 7. Something new.
        return FactDecision.Of(FactAction.Add, null, "new");
    }

    /// <summary>
    /// For a candidate stated at a known earlier time (a fact carried over by an identity merge): an UPDATE or a
    /// DELETE of a fact that was stated later becomes no change with reason <see cref="OlderEvidence"/>, because the
    /// newer statement wins. "Stated" is <see cref="MemoryFact.UpdatedAt"/>, the last time evidence touched the fact.
    /// Without <paramref name="statedAt"/> the candidate is the newest evidence and the decision stands.
    /// </summary>
    public static FactDecision KeepNewer(FactDecision decision, DateTimeOffset? statedAt)
    {
        ArgumentNullException.ThrowIfNull(decision);
        return statedAt is { } at
            && decision.Action is FactAction.Update or FactAction.Delete
            && decision.Target is { } target
            && target.UpdatedAt > at
            ? FactDecision.Of(FactAction.None, target, OlderEvidence)
            : decision;
    }

    /// <summary>
    /// Whether two JSON values are the same: strings compare trimmed and case-insensitively, everything else
    /// structurally.
    /// </summary>
    public static bool SameValue(string a, string b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        try
        {
            using var left = JsonDocument.Parse(a);
            using var right = JsonDocument.Parse(b);
            if (left.RootElement.ValueKind == JsonValueKind.String && right.RootElement.ValueKind == JsonValueKind.String)
            {
                return string.Equals(
                    left.RootElement.GetString()!.Trim(), right.RootElement.GetString()!.Trim(), StringComparison.OrdinalIgnoreCase);
            }

            return JsonElement.DeepEquals(left.RootElement, right.RootElement);
        }
        catch (JsonException)
        {
            return string.Equals(a, b, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// The confidence a matching candidate leaves an active fact with: repeated evidence never lowers it, and a
    /// stronger statement raises it to the candidate's confidence.
    /// </summary>
    public static double Reinforced(double existing, double candidate) => Math.Max(existing, candidate);
}
