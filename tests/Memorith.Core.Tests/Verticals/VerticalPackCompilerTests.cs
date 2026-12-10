using Memorith.Core.Signals;
using Memorith.Core.Verticals;
using Memorith.TestKit.Verticals;
using Shouldly;

namespace Memorith.Core.Tests.Verticals;

/// <summary>Validation of a pack (T3c.1): every failure is reported with a clear message, and all of them at once.</summary>
public class VerticalPackCompilerTests
{
    private const string ValidRules = """
        "factRules": {
          "family-hotels": {
            "match": { "subject": "travel_party", "predicate": "is", "values": [ "family" ] },
            "effects": [
              { "type": "boost", "attribute": "kidsClub", "value": "true", "weight": 0.3, "kinds": [ "hotel" ] },
              { "type": "exclude", "attribute": "adultsOnly", "value": "true", "kinds": [ "hotel" ] }
            ],
            "explanationKey": "reason.family",
            "label": "Great for families"
          },
          "visited": {
            "match": { "subject": "destination", "semantics": "experienced", "about": "self" },
            "effects": [ { "type": "excludeNamedItem", "kinds": [ "destination" ] } ]
          },
          "cheap": {
            "match": { "subject": "budget" },
            "effects": [ { "type": "require", "attribute": "price", "comparison": "equals" } ]
          }
        }
        """;

    [Fact]
    public void A_valid_pack_compiles()
    {
        var pack = TestVerticals.FromJson(Pack(rules: ValidRules), "demo");

        pack.Name.ShouldBe("demo");
        pack.ToString().ShouldBe("demo.v1");
        pack.AboutOthers.ShouldBe(AboutPolicy.Companion);
        pack.Predicates.SemanticsOf("visited").ShouldBe(PredicateSemantics.Experienced);
        pack.ItemKinds.Select(k => k.Name).ShouldBe(["destination", "hotel"]);
        pack.EventKindAliases["booking"].ShouldBe(SignalKind.Order);
        pack.EventKindAliases["support"].ShouldBe(SignalKind.SupportNote);
        pack.CdpTraits.ShouldHaveSingleItem().ShouldBe(new CdpTrait("travelParty", CdpTraitSource.Fact, "travel_party", CdpTraitReduction.Latest, 3, CdpTraitValueType.String));
        TestVerticals.Travel.CdpTraits.Single(t => t.Key == "travelParty").Values.ShouldBe(["solo", "couple", "family", "friends"]);

        pack.FactRules.Select(r => r.Id).ShouldBe(["cheap", "family-hotels", "visited"]);
        var family = pack.FactRules.Single(r => r.Id == "family-hotels");
        family.Match.ShouldBe(family.Match with { Subject = "travel_party", Predicate = "is", Semantics = null, About = null });
        family.Match.Values.ShouldBe(["family"]);
        family.Effects[0].ShouldBe(new FactRuleEffect(FactRuleEffectType.Boost, "kidsClub", "true", AttributeComparison.Equal, 0.3, family.Effects[0].Kinds));
        family.Effects[0].Kinds.ShouldBe(["hotel"]);
        family.ExplanationKey.ShouldBe("reason.family");
        pack.FactRules.Single(r => r.Id == "visited").Match.About.ShouldBe(FactAbout.Self);
        pack.FactRules.Single(r => r.Id == "visited").Effects[0].Attribute.ShouldBeNull();
    }

    [Fact]
    public void Unknown_predicate_semantics_fails()
    {
        var ex = Should.Throw<VerticalPackException>(() => TestVerticals.FromJson(Pack(predicates: """{ "is": { "semantics": "state" }, "loves": { "semantics": "positiv" } }""")));

        ex.Errors.ShouldHaveSingleItem().ShouldBe("predicate 'loves': unknown semantics 'positiv'; expected positive, negative, state, experienced, neutral.");
        ex.Message.ShouldStartWith("Vertical pack 'demo' is invalid:");
    }

    [Fact]
    public void A_predicate_without_semantics_fails() =>
        Should.Throw<VerticalPackException>(() => TestVerticals.FromJson(Pack(predicates: """{ "is": {} }""")))
            .Errors.ShouldHaveSingleItem().ShouldContain("predicate 'is': unknown semantics ''");

    [Fact]
    public void Duplicate_item_kinds_fail()
    {
        var kinds = """[ { "name": "hotel" }, { "name": "destination" }, { "name": "Hotel" } ]""";

        Should.Throw<VerticalPackException>(() => TestVerticals.FromJson(Pack(kinds: kinds)))
            .Errors.ShouldBe(["itemKinds[2]: name 'Hotel' must be lower case letters, digits, '_' or '-', starting with a letter."]);
        Should.Throw<VerticalPackException>(() => TestVerticals.FromJson(Pack(kinds: """[ { "name": "hotel" }, { "name": "hotel" } ]""")))
            .Errors.ShouldBe(["itemKinds: kind 'hotel' is listed twice."]);
    }

    [Fact]
    public void A_pack_needs_predicates_and_item_kinds()
    {
        var ex = Should.Throw<VerticalPackException>(() => TestVerticals.FromJson(Pack(predicates: "{}", kinds: "[]")));

        ex.Errors.ShouldBe(["predicates: at least one predicate is needed.", "itemKinds: at least one item kind is needed."]);
    }

    [Fact]
    public void A_rule_naming_an_unknown_item_kind_fails()
    {
        var rules = """
            "factRules": { "r": { "match": { "subject": "travel_party" }, "effects": [ { "type": "boost", "attribute": "kidsClub", "weight": 0.2, "kinds": [ "cruise" ] } ] } }
            """;

        Should.Throw<VerticalPackException>(() => TestVerticals.FromJson(Pack(rules: rules)))
            .Errors.ShouldHaveSingleItem().ShouldBe("factRules 'r' effects[0]: item kind 'cruise' is not declared in itemKinds (destination, hotel).");
    }

    [Fact]
    public void A_rule_naming_an_unknown_attribute_fails()
    {
        // kidsClub belongs to hotels, not destinations.
        var rules = """
            "factRules": { "r": { "match": { "subject": "travel_party" }, "effects": [ { "type": "require", "attribute": "kidsClub", "kinds": [ "destination" ] } ] } }
            """;

        Should.Throw<VerticalPackException>(() => TestVerticals.FromJson(Pack(rules: rules)))
            .Errors.ShouldHaveSingleItem()
            .ShouldBe("factRules 'r' effects[0]: attribute 'kidsClub' is not declared by item kind(s) destination and is not a built-in item field.");
    }

    [Fact]
    public void A_rule_without_kinds_may_name_any_kinds_attribute_or_a_built_in_field()
    {
        var rules = """
            "factRules": { "r": { "match": { "subject": "travel_party" }, "effects": [
              { "type": "boost", "attribute": "KIDSCLUB", "weight": 0.2 },
              { "type": "exclude", "attribute": "brand", "comparison": "contains" } ] } }
            """;

        var rule = TestVerticals.FromJson(Pack(rules: rules)).FactRules.ShouldHaveSingleItem();

        rule.Effects[0].Kinds.ShouldBeEmpty();
        rule.Effects[1].Comparison.ShouldBe(AttributeComparison.Contains);
    }

    [Fact]
    public void Rule_problems_are_all_reported()
    {
        var rules = """
            "factRules": { "Bad Id": {
              "match": { "predicate": "loves", "semantics": "warm", "about": "neighbour" },
              "effects": [
                { "type": "promote", "attribute": "kidsClub" },
                { "type": "boost", "attribute": "kidsClub", "comparison": "like" },
                { "type": "require" } ],
              "explanationKey": "reason.missing" } }
            """;

        var errors = Should.Throw<VerticalPackException>(() => TestVerticals.FromJson(Pack(rules: rules))).Errors;

        errors.ShouldBe(
        [
            "factRules 'Bad Id': the id must be lower case letters, digits, '_' or '-', starting with a letter.",
            "factRules 'Bad Id': match.subject is required.",
            "factRules 'Bad Id': match.predicate 'loves' is not a predicate of the pack.",
            "factRules 'Bad Id': unknown match.semantics 'warm'; expected positive, negative, state, experienced, neutral.",
            "factRules 'Bad Id': unknown match.about 'neighbour'; expected self, companion, other.",
            "factRules 'Bad Id' effects[0]: unknown type 'promote'; expected require, exclude, boost, excludeNamedItem.",
            "factRules 'Bad Id' effects[1]: unknown comparison 'like'; expected equals, contains.",
            "factRules 'Bad Id' effects[1]: a boost needs a positive weight.",
            "factRules 'Bad Id' effects[2]: attribute is required for require.",
            "factRules 'Bad Id': explanationKey 'reason.missing' has no text in the pack's explanations.",
        ]);
    }

    [Fact]
    public void A_rule_needs_an_effect() =>
        Should.Throw<VerticalPackException>(() => TestVerticals.FromJson(Pack(rules: """ "factRules": { "r": { "match": { "subject": "diet" } } } """)))
            .Errors.ShouldBe(["factRules 'r': at least one effect is needed."]);

    [Theory]
    [InlineData("""{ "booking": "reservation" }""", "eventKindAliases 'booking': unknown event kind 'reservation'; expected one of VIEW, ADD, CHECKOUT, SEARCH, IDENTITY, ORDER, CHAT, REVIEW, SUPPORT_NOTE.")]
    [InlineData("""{ "order": "chat" }""", "eventKindAliases 'order': a built-in event kind cannot be an alias.")]
    public void Event_kind_alias_problems_fail(string aliases, string error) =>
        Should.Throw<VerticalPackException>(() => TestVerticals.FromJson(Pack(aliases: aliases))).Errors.ShouldBe([error]);

    [Theory]
    [InlineData("""{ "aboutOthers": "ignore" }""", "aboutOthers: unknown policy 'ignore'; expected drop, context, companion.")]
    [InlineData("""{ "version": 0 }""", "version must be 1 or higher.")]
    [InlineData("""{ "name": "Demo Pack" }""", "name 'Demo Pack' must be lower case letters, digits, '_' or '-', starting with a letter.")]
    [InlineData("""{ "name": "other" }""", "name 'other' does not match the pack it was loaded as ('demo').")]
    [InlineData("""{ "preFilterPhrases": [ "booking status", " " ] }""", "preFilterPhrases[1] is empty.")]
    [InlineData("""{ "explanations": { "reason.x": "" } }""", "explanations 'reason.x': the text is empty.")]
    [InlineData("""{ "cdpTraits": { "party": { "from": "travel_party" } } }""", "cdpTraits 'party': from 'travel_party' must be fact:{subject}, aggregate:{dimension} or profile:{field}.")]
    [InlineData("""{ "cdpTraits": { "party": { "from": "fact:travel_party", "reduce": "first" } } }""", "cdpTraits 'party': unknown reduce 'first'; expected latest, top.")]
    [InlineData("""{ "cdpTraits": { "brands": { "from": "aggregate:brand", "reduce": "top", "top": 0 } } }""", "cdpTraits 'brands': top must be 1 or more.")]
    [InlineData("""{ "cdpTraits": { "1st": { "from": "fact:x" } } }""", "cdpTraits '1st': the key must be letters and digits, starting with a letter (it becomes a camelCase CDP key, ADR-0017).")]
    [InlineData("""{ "cdpTraits": { "travel_party": { "from": "fact:x" } } }""", "cdpTraits 'travel_party': the key must be letters and digits, starting with a letter (it becomes a camelCase CDP key, ADR-0017).")]
    [InlineData("""{ "cdpTraits": { "colours": { "from": "aggregate:colour" } } }""", "cdpTraits 'colours': unknown aggregate dimension 'colour'; expected brand, category, price_band or product.")]
    [InlineData("""{ "cdpTraits": { "age": { "from": "profile:age" } } }""", "cdpTraits 'age': unknown profile field 'age'; expected lastMemoryUpdate.")]
    [InlineData("""{ "cdpTraits": { "brand": { "from": "aggregate:brand", "values": [ "nike" ] } } }""", "cdpTraits 'brand': values apply only to fact:{subject} traits.")]
    [InlineData("""{ "cdpTraits": { "budget": { "from": "fact:budget", "type": "number", "values": [ "low" ] } } }""", "cdpTraits 'budget': values need type string or list.")]
    [InlineData("""{ "cdpTraits": { "party": { "from": "fact:travel_party", "values": [ "family", " " ] } } }""", "cdpTraits 'party': values must be a non-empty list of non-blank phrases.")]
    [InlineData("""{ "cdpTraits": { "party": { "from": "fact:travel_party", "values": [] } } }""", "cdpTraits 'party': values must be a non-empty list of non-blank phrases.")]
    public void Other_problems_fail(string patch, string error) =>
        Should.Throw<VerticalPackException>(() => TestVerticals.FromJson(Patch(Pack(), patch), "demo")).Errors.ShouldBe([error]);

    [Fact]
    public void A_missing_prompt_fragment_or_extraction_prompt_fails_when_prompts_are_checked()
    {
        var definition = new VerticalPackDefinition
        {
            Name = "demo",
            Version = 1,
            AboutOthers = "drop",
            PromptFragment = "demo.v9",
            Predicates = { ["is"] = new PredicateDefinitionOptions { Semantics = "state" } },
            ItemKinds = [new ItemKindOptions { Name = "product" }],
        };

        var pack = VerticalPackCompiler.Compile(definition);
        pack.PromptFragment.ShouldBe("demo.v9");
        pack.ExtractionPrompt.ShouldBe(VerticalPackCompiler.DefaultExtractionPrompt);
        Should.Throw<VerticalPackException>(() => VerticalPackCompiler.Compile(definition, fragmentExists: _ => false, promptExists: _ => true))
            .Errors.ShouldBe(["promptFragment 'demo.v9' is not an embedded prompt fragment."]);

        definition.ExtractionPrompt = "extraction.v9";
        Should.Throw<VerticalPackException>(() => VerticalPackCompiler.Compile(definition, fragmentExists: _ => true, promptExists: v => v != "extraction.v9"))
            .Errors.ShouldBe(["extractionPrompt 'extraction.v9' is not an embedded prompt."]);
    }

    [Fact]
    public void The_assistant_prompt_defaults_and_its_fragment_is_optional_but_checked()
    {
        var definition = new VerticalPackDefinition
        {
            Name = "demo",
            Version = 1,
            AboutOthers = "drop",
            Predicates = { ["is"] = new PredicateDefinitionOptions { Semantics = "state" } },
            ItemKinds = [new ItemKindOptions { Name = "product" }],
        };

        var pack = VerticalPackCompiler.Compile(definition);
        pack.AssistantPrompt.ShouldBe(VerticalPackCompiler.DefaultAssistantPrompt);
        pack.AssistantFragment.ShouldBeNull();

        definition.AssistantPrompt = "assistant.v9";
        definition.AssistantFragment = "assistant.demo.v9";
        Should.Throw<VerticalPackException>(() => VerticalPackCompiler.Compile(definition, fragmentExists: _ => false, promptExists: v => v != "assistant.v9"))
            .Errors.ShouldBe([
                "assistantPrompt 'assistant.v9' is not an embedded prompt.",
                "assistantFragment 'assistant.demo.v9' is not an embedded prompt fragment.",
            ]);
    }

    [Fact]
    public void The_ask_prompt_defaults_and_its_fragment_is_optional_but_checked()
    {
        var definition = new VerticalPackDefinition
        {
            Name = "demo",
            Version = 1,
            AboutOthers = "drop",
            Predicates = { ["is"] = new PredicateDefinitionOptions { Semantics = "state" } },
            ItemKinds = [new ItemKindOptions { Name = "product" }],
        };

        var pack = VerticalPackCompiler.Compile(definition);
        pack.AskPrompt.ShouldBe(VerticalPackCompiler.DefaultAskPrompt);
        pack.AskFragment.ShouldBeNull();

        definition.AskPrompt = "ask.v9";
        definition.AskFragment = "ask.demo.v9";
        Should.Throw<VerticalPackException>(() => VerticalPackCompiler.Compile(definition, fragmentExists: _ => false, promptExists: v => v != "ask.v9"))
            .Errors.ShouldBe([
                "askPrompt 'ask.v9' is not an embedded prompt.",
                "askFragment 'ask.demo.v9' is not an embedded prompt fragment.",
            ]);
    }

    private static string Pack(string? predicates = null, string? kinds = null, string? aliases = null, string? rules = null) => $$"""
        {
          "name": "demo",
          "version": 1,
          "aboutOthers": "companion",
          "predicates": {{predicates ?? """{ "is": { "semantics": "state" }, "prefers": { "semantics": "positive" }, "visited": { "semantics": "experienced" } }"""}},
          "itemKinds": {{kinds ?? """[ { "name": "destination", "attributes": [ "seasons" ] }, { "name": "hotel", "attributes": [ "kidsClub", "adultsOnly" ] } ]"""}},
          "eventKindAliases": {{aliases ?? """{ "booking": "ORDER", "support": "support_note" }"""}},
          "explanations": { "reason.family": "Great for families" },
          "cdpTraits": { "travelParty": { "from": "fact:travel_party" } }{{(rules is null ? string.Empty : "," + rules)}}
        }
        """;

    /// <summary>Replaces top-level values of <paramref name="json"/> with those in <paramref name="patch"/>.</summary>
    private static string Patch(string json, string patch)
    {
        var target = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        foreach (var (key, value) in System.Text.Json.Nodes.JsonNode.Parse(patch)!.AsObject().ToList())
        {
            target[key] = value?.DeepClone();
        }

        return target.ToJsonString();
    }
}
