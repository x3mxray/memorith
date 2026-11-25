using System.Text.Json;
using Memorith.Core.Behaviour;
using Memorith.Core.Memory;
using Memorith.Core.Recommendations;
using Memorith.TestKit.Verticals;
using Shouldly;

namespace Memorith.Core.Tests.Recommendations;

/// <summary>The profile builder's pure part (T3.1): facts and aggregates → text, filters, affinities, hashes.</summary>
public class GuestProfileComposerTests
{
    private static readonly Guid Tenant = Guid.CreateVersion7();
    private static readonly Guid Guest = Guid.CreateVersion7();
    private static readonly DateTimeOffset Now = new(2026, 11, 6, 12, 0, 0, TimeSpan.Zero);

    private static readonly ProfileCompositionSettings Settings = new ProfileCompositionSettings
    {
        FilterableAttributes = ["material", "olfactoryFamily"],
        SizeCategories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["shoe_size"] = "Shoes" },
    }.WithPack(TestVerticals.Retail);

    [Fact]
    public void Active_facts_make_the_text_and_inactive_ones_never_count()
    {
        var active = Fact("brand", "prefers", "nike", "Prefers Nike running shoes");
        var superseded = Fact("shoe_size", "is", "eu 42", "Wears EU 42");
        superseded.Supersede(Guid.CreateVersion7(), Now);
        var erased = Fact("colour", "prefers", "red", "Likes red");
        erased.Erase(Now);
        var expiredByTime = Fact("gift", "wants", "watch", "Wants a watch as a gift", expiresAt: Now.AddDays(-1));

        var profile = GuestProfileComposer.Compose([active, superseded, erased, expiredByTime], [], [], Now, Settings);

        profile.Text.ShouldBe("What the shopper told us:\n- Prefers Nike running shoes");
        profile.TextHash.ShouldBe(GuestProfileComposer.Sha256(profile.Text));
        profile.Filters.Sizes.ShouldBeEmpty();
        profile.TopAffinities.ShouldBe([new Affinity(ProductFields.Brand, "nike", 0.9, AffinityOrigin.Fact, null, active.Id)]);
    }

    [Fact]
    public void Avoids_facts_become_exclusions_and_stay_out_of_the_text()
    {
        var leather = Fact("material", "avoids", "leather", "Avoids leather");
        var brand = Fact("brand", "dislikes", "acme", "Dislikes Acme");
        var family = Fact("olfactory_family", "avoids", "Woody", "Avoids woody scents");
        var unmapped = Fact("style", "avoids", "neon", "Avoids neon styles");
        var likesAcme = Fact("brand", "prefers", "acme", "Used to like Acme");

        var profile = GuestProfileComposer.Compose([leather, brand, family, unmapped, likesAcme], [], [], Now, Settings);

        profile.Filters.Exclusions.ShouldBe(
        [
            new Exclusion("brand", "acme", brand.Id),
            new Exclusion("material", "leather", leather.Id),
            new Exclusion("olfactoryFamily", "Woody", family.Id),
            new Exclusion("style", "neon", unmapped.Id),
        ]);
        profile.Text.ShouldNotContain("Avoids");
        profile.Text.ShouldNotContain("Dislikes");
        profile.TopAffinities.ShouldBeEmpty("an excluded value is never an affinity");
    }

    [Fact]
    public void Budget_sizes_and_already_bought_become_filters()
    {
        var older = Fact("budget", "is", "under 300 eur", "Budget under 300 EUR", updatedAt: Now.AddDays(-10));
        var newer = Fact("budget", "is", "50-120 eur", "Budget 50 to 120 EUR", updatedAt: Now.AddDays(-1));
        var shoe = Fact("shoe_size", "is", "eu 43", "Wears shoe size EU 43");
        var shirt = Fact("shirt_size", "is", "m", "Wears shirt size M");

        var profile = GuestProfileComposer.Compose([older, newer, shoe, shirt], [], ["SKU-2", " SKU-1 ", "SKU-2"], Now, Settings);

        profile.Filters.Budget.ShouldBe(new Budget(50, 120, "EUR"));
        profile.Filters.Sizes.ShouldBe([new SizePreference("m"), new SizePreference("43", "Shoes"), new SizePreference("eu 43", "Shoes")]);
        profile.Filters.AlreadyBought.ShouldBe(["SKU-1", "SKU-2"]);
        profile.Text.ShouldContain("Wears shoe size EU 43");
    }

    [Fact]
    public void Behaviour_aggregates_are_normalized_to_0_1_and_merged_with_fact_affinities()
    {
        var aggregates = new[]
        {
            Aggregate(AffinityDimension.Brand, "nike", 15),     // 15 / (15 + 5) = 0.75
            Aggregate(AffinityDimension.Brand, "adidas", 5),    // 0.5
            Aggregate(AffinityDimension.Brand, "rare", 0.2),    // 0.038: dropped
            Aggregate(AffinityDimension.Category, "running", 5),
            Aggregate(AffinityDimension.PriceBand, "50-100", 6),
            Aggregate(AffinityDimension.Product, "SKU-1", 50),  // product aggregates are not affinities
        };
        var nike = Fact("brand", "prefers", "Nike", "Prefers Nike", confidence: 0.95);

        var profile = GuestProfileComposer.Compose([nike], aggregates, [], Now, Settings);

        profile.TopAffinities.ShouldBe(
        [
            new Affinity("brand", "Nike", 0.95, AffinityOrigin.Fact, null, nike.Id),
            new Affinity("brand", "adidas", 0.5),
            new Affinity("category", "running", 0.5),
            new Affinity("priceBand", "50-100", 0.5),
        ]);
        profile.TopAffinities.ShouldAllBe(a => a.Score >= 0 && a.Score <= 1);
        profile.Text.ShouldContain("Brands they engage with most: nike, adidas");
        profile.Text.ShouldContain("Categories they engage with most: running");
        profile.Text.ShouldContain("Usual price bands: 50-100");
        profile.Text.ShouldNotContain("SKU-1");
        profile.Text.ShouldNotContain("rare");
    }

    [Fact]
    public void Affinities_are_capped()
    {
        var aggregates = Enumerable.Range(1, 30).Select(i => Aggregate(AffinityDimension.Category, $"c{i:D2}", i)).ToArray();

        var profile = GuestProfileComposer.Compose([], aggregates, [], Now, Settings with { MaxAffinities = 20 });

        profile.TopAffinities.Count.ShouldBe(20);
        profile.TopAffinities[0].Value.ShouldBe("c30");
    }

    [Fact]
    public void The_same_memory_gives_the_same_text_and_hash_later_in_time()
    {
        var facts = new[] { Fact("brand", "prefers", "nike", "Prefers Nike"), Fact("material", "avoids", "leather", "Avoids leather") };
        var aggregates = new[] { Aggregate(AffinityDimension.Brand, "nike", 30), Aggregate(AffinityDimension.Brand, "puma", 10) };

        var first = GuestProfileComposer.Compose(facts, aggregates, ["SKU-1"], Now, Settings);
        var later = GuestProfileComposer.Compose([.. facts.Reverse()], [.. aggregates.Reverse()], ["SKU-1"], Now.AddHours(1), Settings);

        later.Text.ShouldBe(first.Text);
        later.TextHash.ShouldBe(first.TextHash);
        GuestProfileComposer.ProfileHash(later.TextHash, later.Filters, later.TopAffinities)
            .ShouldBe(GuestProfileComposer.ProfileHash(first.TextHash, first.Filters, first.TopAffinities));
    }

    [Fact]
    public void A_new_exclusion_changes_the_profile_hash_but_not_the_text()
    {
        var nike = Fact("brand", "prefers", "nike", "Prefers Nike");
        var before = GuestProfileComposer.Compose([nike], [], [], Now, Settings);
        var after = GuestProfileComposer.Compose([nike, Fact("material", "avoids", "leather", "Avoids leather")], [], [], Now, Settings);

        after.TextHash.ShouldBe(before.TextHash);
        GuestProfileComposer.ProfileHash(after.TextHash, after.Filters, after.TopAffinities)
            .ShouldNotBe(GuestProfileComposer.ProfileHash(before.TextHash, before.Filters, before.TopAffinities));
    }

    [Fact]
    public void Nothing_known_is_empty()
    {
        var profile = GuestProfileComposer.Compose([], [], [], Now, Settings);

        profile.IsEmpty.ShouldBeTrue();
        profile.Text.ShouldBeEmpty();
        profile.TextHash.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("\"under 100 eur\"", null, 100.0, "EUR")]
    [InlineData("\"50-100\"", 50.0, 100.0, null)]
    [InlineData("\"between 50 and 100 usd\"", 50.0, 100.0, "USD")]
    [InlineData("\"at least 30\"", 30.0, null, null)]
    [InlineData("\"£200\"", null, 200.0, "GBP")]
    [InlineData("\"1,500 dollars max\"", null, 1500.0, "USD")]
    [InlineData("150", null, 150.0, null)]
    [InlineData("{\"min\": 20, \"max\": 80, \"currency\": \"eur\"}", 20.0, 80.0, "EUR")]
    public void Budgets_parse(string json, double? min, double? max, string? currency)
    {
        BudgetParser.Parse(json).ShouldBe(new Budget((decimal?)min, (decimal?)max, currency));
    }

    [Fact]
    public void A_budget_without_an_amount_is_ignored()
    {
        BudgetParser.Parse("\"cheap\"").ShouldBeNull();
        BudgetParser.Parse("\"80\"", "min_price").ShouldBe(new Budget(80, null));
    }

    private static MemoryFact Fact(
        string subject, string predicate, string value, string text, double confidence = 0.9, DateTimeOffset? expiresAt = null, DateTimeOffset? updatedAt = null)
    {
        var at = updatedAt ?? Now.AddDays(-2);
        var fact = MemoryFact.CreateCandidate(
            Guid.CreateVersion7(), Tenant, Guest, FactType.Preference, subject, predicate, JsonSerializer.Serialize(value), text, confidence,
            FactSource.Extraction, at, expiresAt);
        fact.Validate(at);
        fact.Activate(at);
        return fact;
    }

    /// <summary>An aggregate whose score is <paramref name="score"/> now (scored now, so no decay).</summary>
    private static BehaviourAggregate Aggregate(AffinityDimension dimension, string key, double score)
    {
        var aggregate = new BehaviourAggregate(Tenant, Guest, dimension, key, Now);
        aggregate.Add(score, Now, TimeSpan.FromDays(30));
        return aggregate;
    }
}
