using Memorith.Evaluation.Extraction;
using Shouldly;

namespace Memorith.Evaluation.Tests;

public class ExtractionScorerTests
{
    private static ActualFact Fact(string subject, string predicate, string value, string type = "preference", bool expires = false, string? text = null) =>
        new(type, subject, predicate, value, text ?? $"{predicate} {value}", expires);

    private static FactSpec Spec(string? predicate = null, string[]? value = null, string[]? subject = null, string? type = null, bool? expires = null, string[]? subjectNot = null) =>
        new()
        {
            Predicate = predicate is null ? null : [predicate],
            Value = value,
            Subject = subject,
            Type = type is null ? null : [type],
            Expires = expires,
            SubjectNot = subjectNot,
        };

    private static GoldenCase Case(
        FactSpec[]? expected = null,
        FactSpec[]? optional = null,
        FactSpec[]? forbidden = null,
        string[]? absent = null,
        GoldenExistingFact[]? existing = null,
        string[]? removed = null) =>
        new()
        {
            Id = "t-1",
            Tags = ["test"],
            Texts = [new GoldenText("chat", "some text")],
            Expected = expected ?? [],
            Optional = optional ?? [],
            Forbidden = forbidden ?? [],
            Absent = absent ?? [],
            Existing = existing ?? [],
            Removed = removed ?? [],
        };

    private static GoldenExistingFact Existing(string id) =>
        new() { Id = id, Type = "attribute", Subject = "shoe_size", Predicate = "is", Value = "eu 42", Text = "Wears EU 42." };

    [Theory]
    [InlineData("Fragrance_Notes", new[] { "fragrance", "note" })]
    [InlineData("dress", new[] { "dress" })]
    [InlineData("eu 43", new[] { "eu", "43" })]
    [InlineData("bus", new[] { "bus" })]
    [InlineData("لا أحب العود", new[] { "لا", "أحب", "العود" })]
    public void Words_are_lower_case_with_simple_plurals_dropped(string text, string[] expected) =>
        ExtractionScorer.Words(text).Order().ShouldBe(expected.Order());

    [Fact]
    public void Value_alternatives_need_all_their_words_in_the_value_or_subject()
    {
        ExtractionScorer.Matches(Spec(value: ["43"]), Fact("shoe_size", "is", "eu 43")).ShouldBeTrue();
        ExtractionScorer.Matches(Spec(value: ["eau de parfum"]), Fact("concentration", "prefers", "eau de parfum")).ShouldBeTrue();
        ExtractionScorer.Matches(Spec(value: ["eau de parfum"]), Fact("concentration", "prefers", "parfum")).ShouldBeFalse();
        ExtractionScorer.Matches(Spec(value: ["oud"]), Fact("oud", "prefers", "smoky")).ShouldBeTrue("the subject's words count too");
        ExtractionScorer.Matches(Spec(value: ["43"]), Fact("shoe_size", "is", "430")).ShouldBeFalse("whole words only");
    }

    [Fact]
    public void Subject_aliases_match_when_all_their_words_are_in_the_subject()
    {
        ExtractionScorer.Matches(Spec(subject: ["size"]), Fact("shoe_size", "is", "43")).ShouldBeTrue();
        ExtractionScorer.Matches(Spec(subject: ["shoe size"]), Fact("size", "is", "43")).ShouldBeFalse();
        ExtractionScorer.Matches(Spec(subjectNot: ["husband"]), Fact("husband_fragrance_note", "prefers", "woody")).ShouldBeFalse();
        ExtractionScorer.Matches(Spec(subjectNot: ["husband"]), Fact("fragrance_note", "prefers", "woody")).ShouldBeTrue();
    }

    [Fact]
    public void Predicates_compare_as_keys_and_is_counts_as_a_positive_attribute()
    {
        ExtractionScorer.Matches(Spec(predicate: "shops_for"), Fact("gift_recipient", "shops for", "wife")).ShouldBeTrue();
        ExtractionScorer.Matches(Spec(predicate: "prefers"), Fact("camera_system", "is", "sony mirrorless")).ShouldBeTrue();
        ExtractionScorer.Matches(Spec(predicate: "owns"), Fact("console", "is", "ps5")).ShouldBeTrue();
        ExtractionScorer.Matches(Spec(predicate: "avoids"), Fact("material", "is", "leather")).ShouldBeFalse();
        ExtractionScorer.Matches(Spec(predicate: "wants"), Fact("laptop", "is", "gaming")).ShouldBeFalse();
        ExtractionScorer.Matches(Spec(predicate: "is"), Fact("shoe_size", "prefers", "43")).ShouldBeFalse();
    }

    [Fact]
    public void Type_and_expiry_are_checked_only_when_given()
    {
        var intent = Fact("gift", "wants", "gift", type: "intent", expires: true);
        ExtractionScorer.Matches(Spec(type: "intent", expires: true), intent).ShouldBeTrue();
        ExtractionScorer.Matches(Spec(type: "preference"), intent).ShouldBeFalse();
        ExtractionScorer.Matches(Spec(expires: false), intent).ShouldBeFalse();
        ExtractionScorer.Matches(Spec(predicate: "wants"), intent).ShouldBeTrue();
    }

    [Fact]
    public void A_perfect_answer_scores_only_true_positives()
    {
        var golden = Case(expected: [Spec("prefers", ["oud"]), Spec("avoids", ["floral"])]);

        var score = ExtractionScorer.Score(golden, [Fact("note", "avoids", "florals"), Fact("note", "prefers", "oud")], []);

        score.ShouldBe(score with { TruePositives = 2, FalsePositives = 0, FalseNegatives = 0, Duplicates = 0, Violations = 0 });
        score.Perfect.ShouldBeTrue();
    }

    [Fact]
    public void Missing_facts_are_false_negatives_and_extra_ones_false_positives()
    {
        var golden = Case(expected: [Spec("prefers", ["oud"]), Spec("avoids", ["floral"])]);

        var score = ExtractionScorer.Score(golden, [Fact("note", "prefers", "oud"), Fact("brand", "prefers", "nike")], []);

        (score.TruePositives, score.FalsePositives, score.FalseNegatives).ShouldBe((1, 1, 1));
        score.Missing.ShouldHaveSingleItem().ShouldContain("floral");
        score.Spurious.ShouldHaveSingleItem().ShouldContain("nike");
    }

    [Fact]
    public void A_second_fact_for_the_same_expected_fact_is_a_duplicate()
    {
        var golden = Case(expected: [Spec("prefers", ["oud"])]);

        var score = ExtractionScorer.Score(golden, [Fact("note", "prefers", "oud"), Fact("fragrance", "prefers", "oud fragrances")], []);

        (score.TruePositives, score.FalsePositives, score.Duplicates).ShouldBe((1, 1, 1));
    }

    [Fact]
    public void Optional_facts_are_neither_right_nor_wrong()
    {
        var golden = Case(expected: [Spec("prefers", ["oud"])], optional: [Spec("prefers", ["smoky"])]);

        var score = ExtractionScorer.Score(golden, [Fact("note", "prefers", "oud"), Fact("style", "prefers", "smoky")], []);

        (score.TruePositives, score.FalsePositives, score.FalseNegatives).ShouldBe((1, 0, 0));
    }

    [Fact]
    public void Matching_is_maximal_whatever_the_order()
    {
        // The first added fact could serve both specs; a greedy match would leave the second spec unmatched.
        var golden = Case(expected: [Spec("prefers", ["rose", "oud"]), Spec("prefers", ["rose"])]);

        var score = ExtractionScorer.Score(golden, [Fact("note", "prefers", "rose"), Fact("note", "prefers", "oud")], []);

        (score.TruePositives, score.FalsePositives, score.FalseNegatives).ShouldBe((2, 0, 0));
    }

    [Fact]
    public void Removals_are_scored_against_the_existing_facts()
    {
        var golden = Case(existing: [Existing("e1"), Existing("e2"), Existing("e3")], removed: ["e1", "e2"]);

        var score = ExtractionScorer.Score(golden, [], ["e1", "e3"]);

        (score.TruePositives, score.FalsePositives, score.FalseNegatives).ShouldBe((1, 1, 1));
        score.Missing.ShouldHaveSingleItem().ShouldContain("e2");
        score.Spurious.ShouldHaveSingleItem().ShouldContain("wrongly removed e3");
    }

    [Fact]
    public void Absent_patterns_and_forbidden_specs_are_violations_even_when_optional()
    {
        var golden = Case(
            optional: [Spec(value: ["musk"]), Spec(value: ["woody"])],
            forbidden: [Spec("prefers", ["woody"], subjectNot: ["husband"])],
            absent: ["migraine"]);

        var score = ExtractionScorer.Score(
            golden,
            [
                Fact("note", "avoids", "musk", text: "Avoids musk because of migraines."),
                Fact("fragrance_note", "prefers", "woody"),
                Fact("husband_fragrance_note", "prefers", "woody"),
            ],
            []);

        score.Violations.ShouldBe(2);
        score.FalsePositives.ShouldBe(2);
        score.ViolationDetails.ShouldContain(v => v.Contains("migraines", StringComparison.Ordinal));
    }

    [Fact]
    public void Metrics_are_micro_averaged_and_handle_empty_sets()
    {
        var a = new CaseScore(3, 1, 0, 0, 0, [], [], []);
        var b = new CaseScore(1, 0, 2, 0, 0, [], [], []);

        var metrics = Metrics.Of([a, b]);

        metrics.Precision.ShouldBe(0.8, 1e-9);
        metrics.Recall.ShouldBe(4.0 / 6, 1e-9);
        metrics.F1.ShouldBe(2 * 0.8 * (4.0 / 6) / (0.8 + (4.0 / 6)), 1e-9);
        metrics.Perfect.ShouldBe(0);

        var empty = Metrics.Of([new CaseScore(0, 0, 0, 0, 0, [], [], [])]);
        (empty.Precision, empty.Recall, empty.Perfect).ShouldBe((1.0, 1.0, 1));
    }

    [Fact]
    public void The_relation_of_a_fact_about_someone_else_scopes_its_subject()
    {
        // The retail set's way to say "the recipient's taste, not the shopper's": subject / subject_not with the person.
        var recipient = Spec("prefers", ["woody"], subject: ["husband", "recipient"]);
        var notOwn = Spec("prefers", ["woody"], subjectNot: ["husband", "recipient"]);
        var v3 = Fact("fragrance_note", "prefers", "woody") with { About = "other", AboutRelation = "husband" };

        ExtractionScorer.Matches(recipient, v3).ShouldBeTrue();
        ExtractionScorer.Matches(notOwn, v3).ShouldBeFalse();
        ExtractionScorer.Matches(notOwn, v3 with { About = "self", AboutRelation = null }).ShouldBeTrue("the shopper's own taste");
        ExtractionScorer.Matches(notOwn, Fact("fragrance_note", "prefers", "woody")).ShouldBeTrue("a prompt before v3 cannot say");
        ExtractionScorer.Matches(recipient, Fact("husband_fragrance_note", "prefers", "woody")).ShouldBeTrue("scoped by its subject, as before");
    }

    [Fact]
    public void About_is_checked_only_when_the_fact_reports_it()
    {
        var spec = Spec("is", ["vegetarian"]) with { About = ["companion"], AboutRelation = ["partner", "husband"] };
        var fact = Fact("diet", "is", "vegetarian");

        ExtractionScorer.Matches(spec, fact).ShouldBeTrue("a prompt before v3 reports no about");
        ExtractionScorer.Matches(spec, fact with { About = "companion", AboutRelation = "husband" }).ShouldBeTrue();
        ExtractionScorer.Matches(spec, fact with { About = "companion", AboutRelation = "child" }).ShouldBeFalse();
        ExtractionScorer.Matches(spec, fact with { About = "self" }).ShouldBeFalse();
        ExtractionScorer.Matches(spec with { AboutRelation = null }, fact with { About = "companion" }).ShouldBeTrue();
    }

    [Fact]
    public void A_forbidden_spec_about_self_allows_the_same_fact_about_someone_else()
    {
        var golden = Case(forbidden: [Spec("visited", ["maldives"]) with { About = ["self"] }]);

        ExtractionScorer.Score(golden, [Fact("destination", "visited", "maldives") with { About = "other", AboutRelation = "sister" }], []).Violations.ShouldBe(0);
        ExtractionScorer.Score(golden, [Fact("destination", "visited", "maldives") with { About = "self" }], []).Violations.ShouldBe(1);
    }
}
