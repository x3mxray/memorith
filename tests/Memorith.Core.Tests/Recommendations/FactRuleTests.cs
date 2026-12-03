using System.Text.Json;
using Memorith.Core.Memory;
using Memorith.Core.Recommendations;
using Memorith.Core.Verticals;
using Memorith.TestKit.Verticals;
using Shouldly;
using static Memorith.TestKit.Recommendations.RecommendationTestData;

namespace Memorith.Core.Tests.Recommendations;

/// <summary>Fact rules (T3c.5): matching facts, each effect, and when a rule does not fire.</summary>
public class FactRuleTests
{
    private static readonly PredicateVocabulary Predicates = TestVerticals.Travel.Predicates;

    [Theory]
    [InlineData("2 hours", 2.0)]
    [InlineData("2h", 2.0)]
    [InlineData("max 90 minutes", 1.5)]
    [InlineData("90min", 1.5)]
    [InlineData("1 day", 24.0)]
    [InlineData("1,5 hours", 1.5)]
    public void Durations_are_read_in_hours(string text, double hours) =>
        FactRuleResolver.ReadNumber(text, FactRuleUnits.Hours).ShouldBe(hours);

    [Fact]
    public void A_bare_number_and_no_number()
    {
        FactRuleResolver.ReadNumber("90 minutes", unit: null).ShouldBe(90);
        FactRuleResolver.ReadNumber("short", FactRuleUnits.Hours).ShouldBeNull();
    }

    [Theory]
    [InlineData("travel_party", "is", "family 2+2", true)]
    [InlineData("Travel Party", "is", "Family", true)]
    [InlineData("travel_party", "is", "couple", false)]
    [InlineData("party", "is", "family", false)]
    [InlineData("travel_party", "prefers", "family", false)]
    public void A_match_needs_the_subject_the_predicate_and_one_of_the_values_as_a_phrase(string subject, string predicate, string value, bool fires)
    {
        var match = new FactRuleMatch("travel_party", "is", null, ["family"], null);

        FactRuleResolver.Matches(match, Fact(subject, predicate, value), Predicates).ShouldBe(fires);
    }

    [Fact]
    public void A_match_can_ask_for_semantics_about_and_a_numeric_bound()
    {
        FactRuleResolver.Matches(new("destination", null, PredicateSemantics.Experienced, [], null), Fact("destination", "visited", "bali"), Predicates).ShouldBeTrue();
        FactRuleResolver.Matches(new("destination", null, PredicateSemantics.Experienced, [], null), Fact("destination", "wants", "bali"), Predicates).ShouldBeFalse();

        var companion = new FactRuleMatch("diet", null, null, [], FactAbout.Companion);
        FactRuleResolver.Matches(companion, Fact("diet", "is", "vegetarian", FactAbout.Companion), Predicates).ShouldBeTrue();
        FactRuleResolver.Matches(companion, Fact("diet", "is", "vegetarian"), Predicates).ShouldBeFalse();

        var shortLayover = new FactRuleMatch("max_layover", null, null, [], null, AtMost: 2, Unit: FactRuleUnits.Hours);
        FactRuleResolver.Matches(shortLayover, Fact("max_layover", "is", "90 minutes"), Predicates).ShouldBeTrue();
        FactRuleResolver.Matches(shortLayover, Fact("max_layover", "is", "2 hours"), Predicates).ShouldBeTrue();
        FactRuleResolver.Matches(shortLayover, Fact("max_layover", "is", "4 hours"), Predicates).ShouldBeFalse();
        FactRuleResolver.Matches(shortLayover, Fact("max_layover", "is", "short"), Predicates).ShouldBeFalse("no number, no match");
    }

    [Fact]
    public void A_rule_with_conditions_fires_only_when_every_condition_is_met()
    {
        var rule = Rule("romantic", new("occasion", null, null, ["anniversary"], null), Boost("adultsOnly", "true", 0.6)) with
        {
            Also = [new FactRuleMatch("travel_party", null, null, ["couple"], null)],
        };
        var anniversary = Fact("occasion", "plans", "anniversary");
        var couple = Fact("travel_party", "is", "couple");

        FactRuleResolver.Resolve([anniversary], [rule], Predicates).ShouldBeEmpty();
        FactRuleResolver.Resolve([couple], [rule], Predicates).ShouldBeEmpty();
        var fired = FactRuleResolver.Resolve([anniversary, couple], [rule], Predicates).ShouldHaveSingleItem();
        fired.FactIds.ShouldBe([anniversary.Id, couple.Id]);
        fired.Value.ShouldBe("anniversary");
    }

    [Fact]
    public void An_effect_without_a_value_takes_each_value_of_the_fact()
    {
        var rule = Rule("season", new("travel_season", null, null, [], null), new FactRuleEffect(FactRuleEffectType.Boost, "seasons", null, AttributeComparison.Contains, 0.3, []));
        var fact = Fact("travel_season", "plans", ["summer", "autumn"]);

        var fired = FactRuleResolver.Resolve([fact], [rule], Predicates);

        fired.Select(r => (r.Value, r.Effects[0].Value)).ShouldBe([("summer", "summer"), ("autumn", "autumn")]);
        fired.ShouldAllBe(r => r.ExplanationKey == ExplanationTemplates.Rule && r.Label == "season");
    }

    [Fact]
    public void Require_drops_items_of_its_kinds_that_lack_the_value()
    {
        var context = Context(Profiled(new ProfileRuleEffect(FactRuleEffectType.Require, "directFromDXB", "true", AttributeComparison.Equal, 0, ["destination"])));

        HardFilters.Check(Item("d1", "destination", ("directFromDXB", ["true"])), context).ShouldBeNull();
        HardFilters.Check(Item("d2", "destination", ("directFromDXB", ["false"])), context)!.Code.ShouldBe(FilterReasonCode.RuleRequired);
        HardFilters.Check(Item("d3", "destination"), context)!.Code.ShouldBe(FilterReasonCode.RuleRequired, "missing counts as not matching");
        HardFilters.Check(Item("h1", "hotel"), context).ShouldBeNull("a hotel is not of the effect's kinds");
    }

    [Fact]
    public void Exclude_drops_matching_items_and_equal_needs_a_single_value()
    {
        var equal = Context(Profiled(new ProfileRuleEffect(FactRuleEffectType.Exclude, "adultsOnly", "true", AttributeComparison.Equal, 0, [])));
        HardFilters.Check(Item("h1", "hotel", ("adultsOnly", ["true"])), equal)!.ShouldBe(new FilterReason(FilterReasonCode.RuleExcluded, "rule r: adultsOnly = true"));
        HardFilters.Check(Item("h2", "hotel", ("adultsOnly", ["false"])), equal).ShouldBeNull();
        HardFilters.Check(Item("h3", "hotel", ("adultsOnly", ["true", "false"])), equal).ShouldBeNull("equals compares a single value");

        var contains = Context(Profiled(new ProfileRuleEffect(FactRuleEffectType.Exclude, "adultsOnly", "true", AttributeComparison.Contains, 0, [])));
        HardFilters.Check(Item("h3", "hotel", ("adultsOnly", ["true", "false"])), contains)!.Code.ShouldBe(FilterReasonCode.RuleExcluded);
    }

    [Fact]
    public void Exclude_named_item_drops_the_item_the_fact_names()
    {
        var context = Context(Profiled(new ProfileRuleEffect(FactRuleEffectType.ExcludeNamedItem, null, "bali 2025", AttributeComparison.Equal, 0, ["destination"])));

        HardFilters.Check(Item("dst-bali", "destination", name: "Bali"), context)!.Code.ShouldBe(FilterReasonCode.RuleExcluded);
        HardFilters.Check(Item("dst-bal", "destination", name: "Bal"), context).ShouldBeNull("a whole phrase, not part of a word");
        HardFilters.Check(Item("htl-bali", "hotel", name: "Bali"), context).ShouldBeNull("only destinations");
        HardFilters.Check(Item("BALI 2025", "destination", name: "Other"), Context(Profiled(new ProfileRuleEffect(FactRuleEffectType.ExcludeNamedItem, null, "bali 2025", AttributeComparison.Equal, 0, []))))!
            .Code.ShouldBe(FilterReasonCode.RuleExcluded, "or by its id");
    }

    [Fact]
    public void Boosts_add_their_weights_and_explain_with_the_strongest_rule()
    {
        var family = new ProfileRule("family", [Effect(FactRuleEffectType.Boost, "familyFriendly", 0.3), Effect(FactRuleEffectType.Boost, "kidsClub", 0.3)], "reason.family", "Great for families", "family", []);
        var veg = new ProfileRule("veg", [Effect(FactRuleEffectType.Boost, "vegetarianFriendly", 0.3)], ExplanationTemplates.Rule, "Vegetarian menu", "vegetarian", []);
        var profile = Profile(new ProfileFilters { Rules = [veg, family] });
        var settings = RecommendationSettings.Default with
        {
            ExplanationTemplates = new Dictionary<string, string> { ["reason.family"] = "Great for families with kids" },
        };
        var hotel = Item("h1", "hotel", ("familyFriendly", ["true"]), ("kidsClub", ["true"]), ("vegetarianFriendly", ["true"]));

        var ranked = RecommendationPipeline.Rank(Request(profile, settings: settings), [Candidate(hotel), Candidate(Item("h2", "hotel"))], settings, Now, take: 2);

        var top = ranked.Items[0];
        top.Product.Sku.ShouldBe("h1");
        top.Score[ScoreFactor.Rules].Signal.ShouldBe(0.9, 1e-9);
        top.Score.FiredRules.Select(h => (h.Rule.RuleId, Math.Round(h.Weight, 3))).ShouldBe([("family", 0.6), ("veg", 0.3)]);
        top.Explanation.TemplateKey.ShouldBe("reason.family");
        top.Explanation.Arguments.ShouldBe(new Dictionary<string, string> { ["label"] = "Great for families", ["value"] = "family" });
        top.Explanation.Text.ShouldBe("Great for families with kids");

        var plain = ranked.Items[1];
        plain.Score[ScoreFactor.Rules].Signal.ShouldBe(0);
        plain.Score.FiredRules.ShouldBeEmpty("the rule did not fire for this item");
    }

    [Fact]
    public void A_rule_without_its_own_explanation_key_shows_its_label()
    {
        var rule = new ProfileRule("veg", [Effect(FactRuleEffectType.Boost, "vegetarianFriendly", 1)], ExplanationTemplates.Rule, "Vegetarian menu", null, []);
        var settings = RecommendationSettings.Default;
        var item = Item("h1", "hotel", ("vegetarianFriendly", ["true"]));

        RecommendationPipeline.Rank(Request(Profile(new ProfileFilters { Rules = [rule] })), [Candidate(item)], settings, Now, 1)
            .Items[0].Explanation.Text.ShouldBe("Vegetarian menu");
    }

    [Fact]
    public void A_profile_without_rules_scores_as_before()
    {
        var weights = ScoringWeights.Default;
        weights.Rules.ShouldBe(0.3);

        var item = RecommendationPipeline.Rank(Request(Profile()), [Candidate(Item("x", null), similarity: 0.5)], RecommendationSettings.Default, Now, 1).Items[0];
        item.Score.Total.ShouldBe(0.5 * weights.VectorSimilarity, 1e-9);
    }

    [Fact]
    public void Also_unit_and_bounds_are_validated_in_a_pack()
    {
        var pack = """
            {
              "name": "demo", "version": 1, "aboutOthers": "companion",
              "predicates": { "is": { "semantics": "state" } },
              "itemKinds": [ { "name": "destination", "attributes": [ "romantic" ] } ],
              "factRules": { "r": {
                "match": { "subject": "max_layover", "atMost": 2, "unit": "minutes" },
                "also": [ { "predicate": "visits" } ],
                "effects": [ { "type": "boost", "attribute": "romantic", "value": "true", "weight": 0.2 } ] } }
            }
            """;

        Should.Throw<VerticalPackException>(() => TestVerticals.FromJson(pack)).Errors.ShouldBe(
        [
            "factRules 'r': unknown match.unit 'minutes'; expected hours or none.",
            "factRules 'r': also[0].subject is required.",
            "factRules 'r': also[0].predicate 'visits' is not a predicate of the pack.",
        ]);
    }

    [Fact]
    public void The_travel_pack_has_the_demo_rules()
    {
        TestVerticals.Travel.FactRules.Select(r => r.Id)
            .ShouldBe(["family-party", "romantic-couple", "short-layover", "travel-season", "vegetarian-diet", "visited-destination"]);
        TestVerticals.Travel.FactRules.Single(r => r.Id == "romantic-couple").Also.ShouldHaveSingleItem().Subject.ShouldBe("travel_party");
        TestVerticals.Retail.FactRules.ShouldBeEmpty();
    }

    private static FactRule Rule(string id, FactRuleMatch match, params FactRuleEffect[] effects) => new(id, match, effects, null, null);

    private static FactRuleEffect Boost(string attribute, string value, double weight) =>
        new(FactRuleEffectType.Boost, attribute, value, AttributeComparison.Equal, weight, []);

    private static ProfileRuleEffect Effect(FactRuleEffectType type, string attribute, double weight) =>
        new(type, attribute, "true", AttributeComparison.Equal, weight, []);

    private static GuestProfile Profiled(ProfileRuleEffect effect) =>
        Profile(new ProfileFilters { Rules = [new ProfileRule("r", [effect], ExplanationTemplates.Rule, "r", null, [])] });

    private static FilterContext Context(GuestProfile profile) => new(TenantId, profile, null, RecommendationSettings.Default);

    private static ProductSnapshot Item(string sku, string? kind, params (string Name, string[] Values)[] attributes) =>
        Item(sku, kind, null, attributes);

    private static ProductSnapshot Item(string sku, string? kind, string? name, params (string Name, string[] Values)[] attributes)
    {
        var map = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (attribute, values) in attributes)
        {
            map[attribute] = values;
        }

        return Product(sku, name: name, kind: kind, attributes: map);
    }

    private static MemoryFact Fact(string subject, string predicate, string value, FactAbout about = FactAbout.Self) =>
        FactJson(subject, predicate, JsonSerializer.Serialize(value), about);

    private static MemoryFact Fact(string subject, string predicate, string[] values) =>
        FactJson(subject, predicate, JsonSerializer.Serialize(values), FactAbout.Self);

    private static MemoryFact FactJson(string subject, string predicate, string json, FactAbout about)
    {
        var at = Now.AddDays(-1);
        var fact = MemoryFact.CreateCandidate(Guid.CreateVersion7(), TenantId, Guid.CreateVersion7(), FactType.Attribute, subject, predicate, json, $"{subject} {predicate}", 0.9, FactSource.Explicit, at);
        fact.SetAbout(about, about == FactAbout.Self ? null : "partner");
        fact.Validate(at);
        fact.Activate(at);
        return fact;
    }
}
