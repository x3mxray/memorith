using System.Text.Json;
using Memorith.Core.Catalog;
using Memorith.Core.Memory;
using Memorith.Core.Recommendations;
using Memorith.Core.Verticals;
using Memorith.Infrastructure.Verticals;
using Memorith.TestKit;
using Memorith.TestKit.Recommendations;
using Memorith.TestKit.Verticals;
using Microsoft.Extensions.Configuration;
using Shouldly;

namespace Memorith.Infrastructure.Tests.Verticals;

/// <summary>
/// The demo persona on the synthetic travel fixture (T3c.5): the real travel pack's fact rules, the real catalog
/// configuration and the engine, with no embeddings, so the order comes from the rules alone.
/// </summary>
public sealed class TravelPersonaTests
{
    private static readonly Guid Tenant = Guid.Parse("7ae1a000-0000-4000-8000-0000000000aa");
    private static readonly Guid Guest = Guid.Parse("7ae1a000-0000-4000-8000-0000000000bb");
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    private static readonly Lazy<(VerticalPack Pack, IConfigurationRoot Config, IReadOnlyList<ProductSnapshot> Items)> World = new(Load);

    private static VerticalPack Pack => World.Value.Pack;

    [Fact]
    public async Task A_family_with_a_vegetarian_partner_who_visited_Bali_and_avoids_long_layovers_in_summer()
    {
        var profile = Profile(
            Fact("travel_party", "is", "family 2+2"),
            Fact("diet", "is", "vegetarian", FactAbout.Companion, "partner"),
            Fact("destination", "visited", "bali 2025"),
            Fact("max_layover", "is", "2 hours"),
            Fact("travel_season", "plans", "summer"));

        var destinations = await RecommendAsync("home-destinations", profile);
        destinations.Items.Take(3).Select(i => i.Product.Sku).ShouldBe(["dst-lisbon", "dst-tbilisi", "dst-zanzibar"]);
        destinations.Items[0].Explanation.Text.ShouldBe("Great for families with kids");
        destinations.Items[0].Score.FiredRules.Select(h => h.Rule.RuleId).ShouldBe(["family-party", "travel-season"]);
        Reason(destinations, "dst-bali").ShouldBe((FilterReasonCode.RuleExcluded, "rule visited-destination: named in \"bali 2025\""));
        Reason(destinations, "dst-kyoto").ShouldBe((FilterReasonCode.RuleRequired, "rule short-layover: needs directFromDXB = true"));
        Reason(destinations, "dst-santorini").Code.ShouldBe(FilterReasonCode.RuleRequired);

        var hotels = await RecommendAsync("destination-hotels", profile, context: "dst-zanzibar");
        hotels.Items.Select(i => i.Product.Sku).ShouldBe(["htl-zanzibar-family", "htl-zanzibar-value"]);
        hotels.Items[0].Explanation.Text.ShouldBe("Great for families with kids");
        hotels.Items[0].Score.FiredRules.Select(h => (h.Rule.RuleId, h.Weight)).ShouldBe([("family-party", 0.6), ("vegetarian-diet", 0.3)]);
        Reason(hotels, "htl-zanzibar-adults").ShouldBe((FilterReasonCode.RuleExcluded, "rule family-party: adultsOnly = true"));
    }

    [Fact]
    public async Task The_same_guest_as_a_couple_on_their_anniversary_gets_romantic_and_adults_only_on_top()
    {
        var profile = Profile(
            Fact("travel_party", "is", "couple"),
            Fact("occasion", "plans", "anniversary"),
            Fact("diet", "is", "vegetarian", FactAbout.Companion, "partner"),
            Fact("destination", "visited", "bali 2025"),
            Fact("max_layover", "is", "2 hours"),
            Fact("travel_season", "plans", "summer"));

        var hotels = await RecommendAsync("destination-hotels", profile, context: "dst-zanzibar");
        hotels.Items.Select(i => i.Product.Sku).ShouldBe(
            ["htl-zanzibar-adults", "htl-zanzibar-family", "htl-zanzibar-value"],
            string.Join("; ", hotels.FilteredOut.Where(f => f.Product.Sku.Contains("zanzibar", StringComparison.Ordinal)).Select(f => $"{f.Product.Sku}: {f.Reason}")));
        hotels.Items[0].Explanation.Text.ShouldBe("Romantic, adults only");

        var destinations = await RecommendAsync("home-destinations", profile);
        destinations.Items[0].Product.Sku.ShouldBe("dst-zanzibar", "romantic and best in summer, with a direct flight");
        destinations.FilteredOut.ShouldContain(f => f.Product.Sku == "dst-bali");
    }

    [Fact]
    public void A_changed_fact_changes_the_profile_hash()
    {
        var family = Compose(Fact("travel_party", "is", "family"));
        var couple = Compose(Fact("travel_party", "is", "couple"));

        family.Filters.Rules.Select(r => r.RuleId).ShouldBe(["family-party"]);
        couple.Filters.Rules.ShouldBeEmpty("a couple alone fires no rule");
        GuestProfileComposer.ProfileHash(null, family.Filters, family.TopAffinities)
            .ShouldNotBe(GuestProfileComposer.ProfileHash(null, couple.Filters, couple.TopAffinities));
    }

    [Fact]
    public void A_companions_need_fires_rules_but_is_never_the_guests_own_exclusion()
    {
        var composed = Compose(Fact("food", "avoids", "seafood", FactAbout.Companion, "partner"), Fact("diet", "is", "vegan", FactAbout.Companion, "partner"));

        composed.Filters.Exclusions.ShouldBeEmpty();
        composed.Filters.Rules.Select(r => r.RuleId).ShouldBe(["vegetarian-diet"]);
        composed.Text.ShouldContain("diet is vegan", Case.Insensitive, "travel keeps a companion's needs in the profile text");

        var retail = GuestProfileComposer.Compose(
            [Fact("food", "avoids", "seafood", FactAbout.Other, "sister"), Fact("brand", "prefers", "aurel", FactAbout.Other, "sister")],
            [], [], Now, ProfileCompositionSettings.Default.WithPack(TestVerticals.Retail));
        retail.IsEmpty.ShouldBeTrue("retail: a gift recipient's taste never counts");
    }

    private static Task<RecommendationResult> RecommendAsync(string slot, GuestProfile profile, string? context = null)
    {
        var options = new RecommendationOptions();
        World.Value.Config.GetSection(RecommendationOptions.SectionName).Bind(options);
        var settings = options.Resolve(Tenant, slot, Catalog().AllFilterableAttributes, Pack.Explanations);

        // Every fixture item is a candidate (the one in-memory provider is capped by its source's limit).
        settings = settings with { Candidates = settings.Candidates with { Popular = 100 } };
        var provider = new InMemoryCandidateProvider("all", CandidateSource.Popular, World.Value.Items.Select(p => new Candidate { Product = p, Sources = CandidateSource.Popular }));
        var engine = new RecommendationEngine([provider], new FixedSettingsProvider(settings), null, new FakeClock(Now));
        return engine.RecommendAsync(new RecommendationRequest { TenantId = Tenant, Slot = slot, Limit = 10, Profile = profile, ContextSku = context, Now = Now }, TestContext.Current.CancellationToken);
    }

    private static (FilterReasonCode Code, string Detail) Reason(RecommendationResult result, string sku) =>
        result.FilteredOut.Single(f => f.Product.Sku == sku).Reason is var r ? (r.Code, r.Detail) : default;

    private static GuestProfile Profile(params MemoryFact[] facts)
    {
        var composed = Compose(facts);
        return new GuestProfile
        {
            GuestId = Guest,
            Filters = composed.Filters,
            TopAffinities = composed.TopAffinities,
            ProfileHash = GuestProfileComposer.ProfileHash(composed.TextHash, composed.Filters, composed.TopAffinities),
        };
    }

    private static ComposedProfile Compose(params MemoryFact[] facts) =>
        GuestProfileComposer.Compose(facts, [], [], Now, new ProfileCompositionSettings { FilterableAttributes = Catalog().AllFilterableAttributes }.WithPack(Pack));

    private static MemoryFact Fact(string subject, string predicate, string value, FactAbout about = FactAbout.Self, string? relation = null)
    {
        var at = Now.AddDays(-1);
        var fact = MemoryFact.CreateCandidate(
            Guid.CreateVersion7(), Tenant, Guest, FactType.Attribute, subject, predicate, JsonSerializer.Serialize(value), $"{subject} {predicate} {value}", 0.9,
            FactSource.Extraction, at);
        fact.SetAbout(about, relation);
        fact.Validate(at);
        fact.Activate(at);
        return fact;
    }

    private static CatalogOptions Catalog()
    {
        var options = new CatalogOptions();
        World.Value.Config.GetSection(CatalogOptions.SectionName).Bind(options);
        return options;
    }

    private static (VerticalPack, IConfigurationRoot, IReadOnlyList<ProductSnapshot>) Load()
    {
        var samples = Path.Combine(AppContext.BaseDirectory, "samples");
        var config = new ConfigurationBuilder().AddJsonFile(Path.Combine(samples, "verticals", "travel", "appsettings.travel.json")).Build();
        var pack = new VerticalPackLoader(new ConfigurationBuilder().Build()).Load("travel");

        var catalog = new CatalogOptions();
        config.GetSection(CatalogOptions.SectionName).Bind(catalog);
        var mapper = new CatalogFieldMapper(catalog);
        var items = new List<ProductSnapshot>();
        foreach (var file in Directory.GetFiles(Path.Combine(samples, "catalog", "travel"), "*.json").Order(StringComparer.Ordinal))
        {
            using var document = JsonDocument.Parse(File.ReadAllText(file));
            foreach (var record in document.RootElement.EnumerateArray())
            {
                var data = mapper.Map(record).Product ?? throw new InvalidOperationException($"{file}: a fixture record does not map.");
                items.Add(ProductSnapshot.From(new Product(Guid.CreateVersion7(), Tenant, "json", data, Now)) with { PublishedAt = null });
            }
        }

        return (pack, config, items);
    }
}
