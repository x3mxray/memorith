using System.Text.Json;
using Memorith.Core.Memory;
using Memorith.Core.Verticals;
using Memorith.TestKit.Verticals;
using Shouldly;

namespace Memorith.Core.Tests.Memory;

public class FactDecisionRulesTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Tenant = Guid.CreateVersion7();
    private static readonly Guid Guest = Guid.CreateVersion7();
    private static readonly FactSimilarityThresholds Thresholds = new();

    [Fact]
    public void A_new_fact_is_added()
    {
        var decision = Decide(Candidate("brand", "prefers", "nike"), [Active("colour", "prefers", "black")]);

        decision.Action.ShouldBe(FactAction.Add);
        decision.Target.ShouldBeNull();
        decision.AddsCandidate(Candidate("brand", "prefers", "nike")).ShouldBeTrue();
    }

    [Fact]
    public void The_same_fact_changes_nothing_even_with_other_case_and_type()
    {
        var known = Active("brand", "prefers", "nike");
        var candidate = FactCandidate.Create(FactType.Intent, "Brand", "prefers", Json(" Nike "), "Likes Nike", 0.7);

        var decision = Decide(candidate, [known]);

        decision.Action.ShouldBe(FactAction.None);
        decision.Target.ShouldBe(known);
        decision.Reason.ShouldBe("exact_match");
        decision.AddsCandidate(candidate).ShouldBeFalse();
    }

    [Fact]
    public void A_new_value_of_a_single_valued_attribute_is_an_update()
    {
        var known = Active("shoe_size", "is", "eu 43");

        var decision = Decide(Candidate("shoe_size", "is", "eu 44"), [known]);

        decision.Action.ShouldBe(FactAction.Update);
        decision.Target.ShouldBe(known);
    }

    [Fact]
    public void Multi_valued_preferences_accumulate()
    {
        var decision = Decide(Candidate("brand", "prefers", "adidas"), [Active("brand", "prefers", "nike")]);

        decision.Action.ShouldBe(FactAction.Add);
    }

    [Fact]
    public void An_opposite_statement_deletes_the_old_fact_and_adds_the_new_one()
    {
        var known = Active("material", "avoids", "leather");
        var candidate = Candidate("material", "prefers", "leather");

        var decision = Decide(candidate, [known]);

        decision.Action.ShouldBe(FactAction.Delete);
        decision.Target.ShouldBe(known);
        decision.Reason.ShouldBe("contradiction");
        decision.AddsCandidate(candidate).ShouldBeTrue();
    }

    [Fact]
    public void A_retraction_deletes_the_matching_fact_and_adds_nothing()
    {
        var known = Active("brand", "prefers", "nike");
        var candidate = Candidate("brand", "prefers", "nike", retracts: true);

        var decision = Decide(candidate, [known]);

        decision.Action.ShouldBe(FactAction.Delete);
        decision.Target.ShouldBe(known);
        decision.AddsCandidate(candidate).ShouldBeFalse();
    }

    [Fact]
    public void A_retraction_without_a_match_does_nothing_or_asks_the_model()
    {
        var other = Active("colour", "prefers", "black");
        var candidate = Candidate("brand", "prefers", "nike", retracts: true);

        Decide(candidate, [other]).Action.ShouldBe(FactAction.None);
        var similar = Decide(candidate, [other], [new SimilarFact(other, 0.85)]);
        similar.Action.ShouldBe(FactAction.Ambiguous);
        similar.Neighbours.ShouldBe([other]);
    }

    [Fact]
    public void A_near_duplicate_of_the_same_type_changes_nothing()
    {
        var known = Active("running", "prefers", "trails");

        var decision = Decide(Candidate("trail_running", "prefers", "yes"), [known], [new SimilarFact(known, 0.97)]);

        decision.Action.ShouldBe(FactAction.None);
        decision.Reason.ShouldBe("near_duplicate");
    }

    [Fact]
    public void A_similar_fact_below_the_duplicate_threshold_is_ambiguous()
    {
        var close = Active("running", "prefers", "trails");
        var far = Active("colour", "prefers", "black");

        var decision = Decide(Candidate("trail_running", "prefers", "yes"), [close, far],
            [new SimilarFact(close, 0.88), new SimilarFact(far, 0.5)]);

        decision.Action.ShouldBe(FactAction.Ambiguous);
        decision.Neighbours.ShouldBe([close]);
        decision.Target.ShouldBeNull();
    }

    [Fact]
    public void Facts_that_are_not_active_are_ignored()
    {
        var old = Active("shoe_size", "is", "eu 43");
        old.Supersede(Guid.CreateVersion7(), T0.AddHours(1));

        Decide(Candidate("shoe_size", "is", "eu 43"), [old], [new SimilarFact(old, 1.0)]).Action.ShouldBe(FactAction.Add);
    }

    [Fact]
    public void A_companion_fact_does_not_supersede_the_guests_own()
    {
        // "I am vegan" and "my husband is vegetarian": both "diet is ...", with "is" single-valued.
        var own = Active("diet", "is", "vegan");

        var decision = Decide(Candidate("diet", "is", "vegetarian").WithAbout(FactAbout.Companion, "husband"), [own], [new SimilarFact(own, 0.9)]);

        decision.Action.ShouldBe(FactAction.Add);
        decision.Reason.ShouldBe("new", "a neighbour about someone else is not ambiguous either");
    }

    [Fact]
    public void A_new_value_for_the_same_companion_supersedes_it()
    {
        var husband = Active("diet", "is", "vegetarian", FactAbout.Companion, "husband");
        var own = Active("diet", "is", "vegan");

        var decision = Decide(Candidate("diet", "is", "pescatarian").WithAbout(FactAbout.Companion, "husband"), [own, husband]);

        decision.Action.ShouldBe(FactAction.Update);
        decision.Target.ShouldBe(husband);
    }

    [Fact]
    public void Different_relations_are_different_people_and_an_unnamed_one_may_be_anyone()
    {
        var son = Active("child_age", "is", "5", FactAbout.Companion, "son");

        Decide(Candidate("child_age", "is", "8").WithAbout(FactAbout.Companion, "daughter"), [son]).Action.ShouldBe(FactAction.Add);
        Decide(Candidate("child_age", "is", "6").WithAbout(FactAbout.Companion, null), [son]).Action.ShouldBe(FactAction.Update);
        Decide(Candidate("child_age", "is", "6").WithAbout(FactAbout.Companion, " Son "), [son]).Target.ShouldBe(son);
    }

    [Fact]
    public void A_retraction_deletes_only_the_fact_about_that_person()
    {
        var husband = Active("diet", "is", "vegetarian", FactAbout.Companion, "husband");
        var own = Active("diet", "is", "vegetarian");

        var decision = Decide(Candidate("diet", "is", "vegetarian", retracts: true).WithAbout(FactAbout.Companion, "husband"), [own, husband]);

        decision.Action.ShouldBe(FactAction.Delete);
        decision.Target.ShouldBe(husband);
        Decide(Candidate("diet", "is", "vegetarian", retracts: true), [husband]).Reason.ShouldBe("retraction_no_match", "the guest's own was never stored");
    }

    [Fact]
    public void A_fact_about_the_guest_ignores_facts_about_others()
    {
        var wife = Active("fragrance_note", "prefers", "rose", FactAbout.Other, "wife");

        Decide(Candidate("fragrance_note", "prefers", "rose"), [wife], [new SimilarFact(wife, 0.99)]).Action.ShouldBe(FactAction.Add);
        Decide(Candidate("fragrance_note", "avoids", "rose"), [wife]).Action.ShouldBe(FactAction.Add, "not a contradiction: a different person");
    }

    [Fact]
    public void The_relation_is_normalized_and_dropped_for_the_guest()
    {
        Candidate("diet", "is", "vegan").WithAbout(FactAbout.Companion, "  Husband ").AboutRelation.ShouldBe("husband");
        Candidate("diet", "is", "vegan").WithAbout(FactAbout.Self, "husband").AboutRelation.ShouldBeNull();
        Candidate("diet", "is", "vegan").About.ShouldBe(FactAbout.Self);
    }

    [Theory]
    [InlineData("\"Nike\"", "\" nike \"", true)]
    [InlineData("{\"eu\": 43}", "{\"eu\":43}", true)]
    [InlineData("{\"eu\": 43}", "{\"eu\": 44}", false)]
    [InlineData("43", "\"43\"", false)]
    public void Values_compare_by_meaning(string a, string b, bool same) => FactDecisionRules.SameValue(a, b).ShouldBe(same);

    [Theory]
    [InlineData("Shoe Size", "shoe_size")]
    [InlineData("  shoe--size ", "shoe_size")]
    [InlineData("BRAND", "brand")]
    public void Keys_are_normalized(string key, string expected) => FactCandidate.NormalizeKey(key).ShouldBe(expected);

    [Fact]
    public void An_older_statement_does_not_replace_or_delete_a_newer_fact()
    {
        // The guest's facts were stated at T0; carried-over evidence from before T0 loses, from after T0 wins.
        var size = Active("shoe_size", "is", "eu 43");
        var update = Decide(Candidate("shoe_size", "is", "eu 44"), [size]);
        var older = FactDecisionRules.KeepNewer(update, T0.AddDays(-1));
        older.Action.ShouldBe(FactAction.None);
        older.Target.ShouldBe(size);
        older.Reason.ShouldBe(FactDecisionRules.OlderEvidence);
        older.AddsCandidate(Candidate("shoe_size", "is", "eu 44")).ShouldBeFalse();
        FactDecisionRules.KeepNewer(update, T0.AddDays(1)).ShouldBe(update, "a later statement still updates");
        FactDecisionRules.KeepNewer(update, null).ShouldBe(update, "new evidence is always the newest");

        var avoids = Active("material", "avoids", "leather");
        var contradiction = Decide(Candidate("material", "prefers", "leather"), [avoids]);
        FactDecisionRules.KeepNewer(contradiction, T0.AddDays(-1)).Reason.ShouldBe(FactDecisionRules.OlderEvidence);

        var add = Decide(Candidate("brand", "prefers", "adidas"), [Active("brand", "prefers", "nike")]);
        FactDecisionRules.KeepNewer(add, T0.AddDays(-1)).ShouldBe(add, "an older fact that conflicts with nothing is still added");
    }

    [Fact]
    public void Reinforcement_never_lowers_confidence() =>
        (FactDecisionRules.Reinforced(0.9, 0.6), FactDecisionRules.Reinforced(0.6, 0.9)).ShouldBe((0.9, 0.9));

    private static FactDecision Decide(FactCandidate candidate, IReadOnlyCollection<MemoryFact> active, IReadOnlyList<SimilarFact>? similar = null) =>
        FactDecisionRules.Decide(candidate, active, similar ?? [], Thresholds, TestVerticals.Retail.Predicates);

    private static FactCandidate Candidate(string subject, string predicate, string value, bool retracts = false) =>
        FactCandidate.Create(FactType.Preference, subject, predicate, Json(value), $"{subject} {predicate} {value}", 0.9, retracts: retracts);

    private static MemoryFact Active(string subject, string predicate, string value, FactAbout about = FactAbout.Self, string? relation = null)
    {
        var fact = MemoryFact.CreateCandidate(
            Guid.CreateVersion7(), Tenant, Guest, FactType.Preference, subject, predicate, Json(value), $"{subject} {predicate} {value}", 0.8,
            FactSource.Extraction, T0);
        fact.SetAbout(about, relation);
        fact.Validate(T0);
        fact.Activate(T0);
        return fact;
    }

    private static string Json(string value) => JsonSerializer.Serialize(value);
}
