using System.Text.Json;
using Memorith.Core.Behaviour;
using Memorith.Core.Cdp;
using Memorith.Core.Memory;
using Memorith.Core.Verticals;
using Memorith.TestKit.Verticals;
using Shouldly;

namespace Memorith.Core.Tests.Cdp;

/// <summary><see cref="CdpTraitProjector"/> (T4.2, ADR-0018): facts and aggregates → <c>memory*</c> keys through the pack's trait map.</summary>
public sealed class CdpTraitProjectorTests
{
    private static readonly Guid Tenant = Guid.CreateVersion7();
    private static readonly Guid Guest = Guid.CreateVersion7();
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
    private static readonly Dictionary<AffinityDimension, TimeSpan> HalfLives = new() { [AffinityDimension.Brand] = TimeSpan.FromDays(30) };

    private static CdpTraitProjectionSettings Travel => CdpTraitProjectionSettings.For(TestVerticals.Travel, "memory", HalfLives);

    [Fact]
    public void The_travel_pack_maps_the_demo_facts_to_memory_keys()
    {
        var facts = new[]
        {
            Fact("travel_party", "is", "family 2+2", Now.AddMinutes(-10)),
            Fact("diet", "is", "vegetarian", Now.AddMinutes(-9), FactAbout.Companion, "husband"),
            Fact("travel_season", "plans", "summer", Now.AddMinutes(-8)),
            Fact("max_layover", "is", "2 hours", Now.AddMinutes(-7)),
            Fact("home_airport", "is", "DXB", Now.AddMinutes(-6)),
        };

        var snapshot = CdpTraitProjector.Project(facts, [], Now, Travel);

        snapshot.Values.ShouldBe(new Dictionary<string, object>
        {
            ["memoryDiet"] = "vegetarian",
            ["memoryLastMemoryUpdate"] = "2026-12-09T11:54:00Z",
            ["memoryMaxLayover"] = "2 hours",
            ["memorySeason"] = "summer",
            ["memoryTravelParty"] = "family",
        }, ignoreOrder: true);
        snapshot.Values.Keys.ShouldBe(["memoryDiet", "memoryLastMemoryUpdate", "memoryMaxLayover", "memorySeason", "memoryTravelParty"], "ordered by key");
        snapshot.Values.Keys.ShouldAllBe(k => CdpKeys.IsValid(k));
    }

    [Fact]
    public void Latest_takes_the_most_recent_fact_and_ignores_superseded_expired_and_negative_ones()
    {
        var old = Fact("travel_party", "is", "family", Now.AddDays(-2));
        old.Supersede(Guid.CreateVersion7(), Now.AddDays(-1));
        var facts = new[]
        {
            old,
            Fact("travel_party", "is", "couple", Now.AddDays(-1)),
            Fact("occasion", "plans", "birthday", Now.AddDays(-3), expiresAt: Now.AddHours(-1)),
            Fact("diet", "avoids", "meat", Now),
        };

        var snapshot = CdpTraitProjector.Project(facts, [], Now, Travel);

        snapshot.Values["memoryTravelParty"].ShouldBe("couple");
        snapshot.Values.ShouldNotContainKey("memoryOccasion", "the intent expired");
        snapshot.Values.ShouldNotContainKey("memoryDiet", "a negative fact is not a trait value");
    }

    [Fact]
    public void Facts_about_others_count_only_with_the_companion_policy()
    {
        var gift = Fact("brand", "prefers", "Nike", Now, FactAbout.Companion, "daughter");
        var pack = TestVerticals.FromJson(RetailWithTraits, "retail");

        CdpTraitProjector.Project([gift], [], Now, CdpTraitProjectionSettings.For(pack, "memory", HalfLives)).IsEmpty
            .ShouldBeTrue("retail stores a gift recipient's taste as context, never as the guest's own");
        CdpTraitProjector.Project([Fact("diet", "is", "vegan", Now, FactAbout.Companion, "wife")], [], Now, Travel).Values["memoryDiet"].ShouldBe("vegan");
        CdpTraitProjector.Project([Fact("diet", "is", "vegan", Now, FactAbout.Other, "neighbour")], [], Now, Travel).Values.ShouldNotContainKey("memoryDiet");
    }

    [Fact]
    public void Top_lists_are_joined_with_a_pipe_and_typed_values_are_converted()
    {
        var pack = TestVerticals.FromJson(RetailWithTraits, "retail");
        var settings = CdpTraitProjectionSettings.For(pack, "memory", HalfLives);
        var facts = new[]
        {
            Fact("brand", "prefers", "Nike", Now.AddDays(-3), confidence: 0.9),
            Fact("brand", "prefers", "Adidas", Now.AddDays(-2), confidence: 0.7),
            Fact("brand", "likes", "nike", Now.AddDays(-1), confidence: 0.6),
            Fact("brand", "prefers", "Puma", Now, confidence: 0.5),
            Fact("budget", "is", "under 150 eur", Now),
            Fact("gift_wrap", "wants", "yes", Now),
        };
        var aggregates = new[] { Aggregate(AffinityDimension.Brand, "asics", 8, Now.AddDays(-1)), Aggregate(AffinityDimension.Brand, "hoka", 3, Now) };

        var snapshot = CdpTraitProjector.Project(facts, aggregates, Now, settings);

        snapshot.Values["memoryPreferredBrands"].ShouldBe("Nike|Adidas", "distinct values by confidence, at most top");
        snapshot.Values["memoryBudget"].ShouldBe(150d);
        snapshot.Values["memoryGiftWrap"].ShouldBe(true);
        snapshot.Values["memoryTopBrand"].ShouldBe("asics", "the strongest aggregate key, decayed to the dimension's latest update");
    }

    [Theory]
    [InlineData("family 2+2", "family")]
    [InlineData("Family", "family")]
    [InlineData("just the two of us, a couple", "couple")]
    [InlineData("solo traveller", "solo")]
    public void A_trait_with_values_carries_the_listed_value_the_fact_contains(string factValue, string expected) =>
        CdpTraitProjector.Project([Fact("travel_party", "is", factValue, Now)], [], Now, Travel).Values["memoryTravelParty"].ShouldBe(expected);

    [Theory]
    [InlineData("families")]
    [InlineData("group of 6")]
    public void A_fact_value_with_none_of_the_values_is_left_out(string factValue) =>
        CdpTraitProjector.Project([Fact("travel_party", "is", factValue, Now)], [], Now, Travel).Values.ShouldNotContainKey("memoryTravelParty");

    [Fact]
    public void Top_lists_map_each_fact_value_and_drop_duplicates_and_misses()
    {
        var pack = TestVerticals.FromJson(RetailWithTraits.Replace(
            "\"giftWrap\"", "\"styles\": { \"from\": \"fact:style\", \"reduce\": \"top\", \"top\": 3, \"type\": \"list\", \"values\": [ \"casual\", \"formal\" ] }, \"giftWrap\"", StringComparison.Ordinal), "retail");
        var facts = new[]
        {
            Fact("style", "prefers", "smart casual", Now.AddDays(-3), confidence: 0.9),
            Fact("style", "prefers", "Casual Friday", Now.AddDays(-2), confidence: 0.8),
            Fact("style", "prefers", "sporty", Now.AddDays(-1), confidence: 0.7),
            Fact("style", "prefers", "formal evening", Now, confidence: 0.6),
        };

        CdpTraitProjector.Project(facts, [], Now, CdpTraitProjectionSettings.For(pack, "memory", HalfLives)).Values["memoryStyles"].ShouldBe("casual|formal");
    }

    [Fact]
    public void The_hash_follows_values_types_and_sinks_but_not_input_order()
    {
        var a = new CdpTraitSnapshot([new("memoryA", "1"), new("memoryB", true)]);
        var b = new CdpTraitSnapshot([new("memoryB", true), new("memoryA", "1")]);

        a.Hash(["event"]).ShouldBe(b.Hash(["event"]));
        a.Hash(["event"]).ShouldNotBe(a.Hash(["event", "dataExtension"]));
        a.Hash(["event"]).ShouldNotBe(new CdpTraitSnapshot([new("memoryA", 1d), new("memoryB", true)]).Hash(["event"]), "a type change is a change");
        JsonDocument.Parse(a.ToJson()).RootElement.GetProperty("memoryB").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public void A_pack_without_traits_projects_nothing() =>
        CdpTraitProjector.Project([Fact("brand", "prefers", "Nike", Now)], [], Now, CdpTraitProjectionSettings.For(TestVerticals.Retail, "memory", HalfLives))
            .IsEmpty.ShouldBeTrue();

    private const string RetailWithTraits = """
        {
          "name": "retail",
          "version": 1,
          "aboutOthers": "context",
          "predicates": {
            "is": { "semantics": "state" },
            "prefers": { "semantics": "positive" },
            "likes": { "semantics": "positive" },
            "wants": { "semantics": "positive" },
            "avoids": { "semantics": "negative" }
          },
          "itemKinds": [ { "name": "product" } ],
          "cdpTraits": {
            "preferredBrands": { "from": "fact:brand", "reduce": "top", "top": 2, "type": "list" },
            "topBrand": { "from": "aggregate:brand" },
            "budget": { "from": "fact:budget", "type": "number" },
            "giftWrap": { "from": "fact:gift_wrap", "type": "boolean" }
          }
        }
        """;

    private static MemoryFact Fact(
        string subject, string predicate, string value, DateTimeOffset at, FactAbout about = FactAbout.Self, string? relation = null,
        double confidence = 0.9, DateTimeOffset? expiresAt = null)
    {
        var fact = MemoryFact.CreateCandidate(
            Guid.CreateVersion7(), Tenant, Guest, FactType.Preference, subject, predicate, JsonSerializer.Serialize(value), $"{subject} {predicate} {value}",
            confidence, FactSource.Extraction, at.AddDays(-30), expiresAt);
        fact.SetAbout(about, relation);
        fact.Validate(at);
        fact.Activate(at);
        return fact;
    }

    private static BehaviourAggregate Aggregate(AffinityDimension dimension, string key, double score, DateTimeOffset at)
    {
        var aggregate = new BehaviourAggregate(Tenant, Guest, dimension, key, at);
        aggregate.Add(score, at, TimeSpan.FromDays(30));
        return aggregate;
    }
}
