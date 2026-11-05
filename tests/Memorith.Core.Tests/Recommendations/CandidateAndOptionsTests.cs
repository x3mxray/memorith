using Memorith.Core.Catalog;
using Memorith.Core.Recommendations;
using Shouldly;
using static Memorith.TestKit.Recommendations.RecommendationTestData;

namespace Memorith.Core.Tests.Recommendations;

public class CandidateMergerTests
{
    [Fact]
    public void Duplicates_merge_sources_and_keep_the_strongest_signals()
    {
        var a = Product("A");
        IReadOnlyList<Candidate> vector = [Candidate(a, CandidateSource.Vector, similarity: 0.7), Candidate(Product("B"), similarity: 0.5)];
        IReadOnlyList<Candidate> coPurchase =
        [
            Candidate(a, CandidateSource.CoPurchase, coPurchase: 0.3, anchor: new ProductRef("X")),
            Candidate(a, CandidateSource.CoPurchase, coPurchase: 0.9, anchor: new ProductRef("Y")),
        ];
        IReadOnlyList<Candidate> popular = [Candidate(a, CandidateSource.Popular, popularity: 40), Candidate(Product("C"), CandidateSource.Popular)];

        var merged = CandidateMerger.Merge([vector, coPurchase, popular]);

        merged.Select(c => c.Product.Sku).ShouldBe(["A", "B", "C"]);
        var first = merged[0];
        first.Sources.ShouldBe(CandidateSource.Vector | CandidateSource.CoPurchase | CandidateSource.Popular);
        first.VectorSimilarity.ShouldBe(0.7);
        first.CoPurchaseWeight.ShouldBe(0.9);
        first.CoPurchaseAnchor.ShouldBe(new ProductRef("Y"));
        first.Popularity.ShouldBe(40);
    }

    [Fact]
    public void Merging_nothing_gives_nothing()
    {
        CandidateMerger.Merge([]).ShouldBeEmpty();
        CandidateMerger.Merge([[], []]).ShouldBeEmpty();
    }
}

public class RecommendationOptionsTests
{
    private static readonly Guid Tenant = Guid.Parse("11111111-1111-4111-8111-111111111111");

    private static RecommendationOptions Options()
    {
        var options = new RecommendationOptions();
        options.Defaults.Weights.VectorSimilarity = 0.5;
        options.Defaults.HiddenCategories.Add("Samples");
        options.Defaults.Explanations["reason.new"] = "Just in";

        var pdp = new SlotOptions();
        pdp.Weights.CoPurchase = 0.6;
        pdp.Rerank.Enabled = true;
        options.Slots["pdp"] = pdp;

        var tenant = new TenantRecommendationOptions();
        tenant.Defaults.Weights.VectorSimilarity = 0.3;
        tenant.Defaults.FilterableAttributes.Add("material");
        tenant.Defaults.Explanations["reason.popular"] = "Trending";
        var tenantPdp = new SlotOptions { MaxLimit = 12 };
        tenantPdp.Boosts.Add(new BoostRuleOptions { Field = "brand", Value = "Aurel", Boost = 0.5 });
        tenant.Slots["PDP"] = tenantPdp;
        options.Tenants[Tenant.ToString("D")] = tenant;
        return options;
    }

    [Fact]
    public void Defaults_apply_when_nothing_is_configured()
    {
        new RecommendationOptions().Resolve(Guid.NewGuid(), "home").ShouldBe(RecommendationSettings.Default);
    }

    [Fact]
    public void Levels_override_from_global_defaults_to_tenant_slot()
    {
        var settings = Options().Resolve(Tenant, "pdp");

        settings.Weights.VectorSimilarity.ShouldBe(0.3); // tenant defaults beat global defaults
        settings.Weights.CoPurchase.ShouldBe(0.6); // global slot
        settings.Weights.Affinity.ShouldBe(ScoringWeights.Default.Affinity);
        settings.Rerank.ShouldBe(new RerankSettings(true, 30));
        settings.MaxLimit.ShouldBe(12); // tenant slot, matched case-insensitively
        settings.HiddenCategories.ShouldBe(["Samples"]);
        settings.FilterableAttributes.ShouldBe(["material"]);
        settings.Boosts.ShouldBe([new BoostRule("brand", "Aurel", 0.5)]);
        settings.ExplanationTemplates["reason.new"].ShouldBe("Just in");
        settings.ExplanationTemplates["reason.popular"].ShouldBe("Trending");
    }

    [Fact]
    public void Other_tenants_and_slots_get_only_the_global_levels()
    {
        var settings = Options().Resolve(Guid.NewGuid(), "home");

        settings.Weights.VectorSimilarity.ShouldBe(0.5);
        settings.Weights.CoPurchase.ShouldBe(ScoringWeights.Default.CoPurchase);
        settings.Rerank.Enabled.ShouldBeFalse();
        settings.Boosts.ShouldBeEmpty();
    }

    [Fact]
    public void Filterable_attributes_fall_back_to_the_catalog_configuration()
    {
        var catalog = new CatalogOptions();
        catalog.FilterableAttributes.Add("olfactoryFamily");
        var provider = new OptionsRecommendationSettingsProvider(() => new RecommendationOptions(), () => catalog);

        provider.Get(Guid.NewGuid(), "home").FilterableAttributes.ShouldBe(["olfactoryFamily"]);
        new OptionsRecommendationSettingsProvider(Options, () => catalog).Get(Tenant, "home").FilterableAttributes.ShouldBe(["material"]);
    }

    [Fact]
    public void Invalid_values_fail_resolution()
    {
        var options = new RecommendationOptions();
        options.Defaults.Weights.Affinity = -1;
        Should.Throw<ArgumentException>(() => options.Resolve(Tenant, "home"));

        var limits = new RecommendationOptions();
        limits.Defaults.Candidates.Vector = -5;
        Should.Throw<ArgumentException>(() => limits.Resolve(Tenant, "home"));

        var halfLife = new RecommendationOptions();
        halfLife.Defaults.RecencyHalfLife = TimeSpan.Zero;
        Should.Throw<ArgumentException>(() => halfLife.Resolve(Tenant, "home"));
    }
}

public class ProductSnapshotTests
{
    [Fact]
    public void Attributes_keep_scalars_and_scalar_arrays_as_strings()
    {
        var attributes = ProductSnapshot.ParseAttributes(
            """{"olfactoryFamily":["Ambery"," Woody "],"volume":100,"vegan":true,"nested":{"a":1},"mixed":["x",{"b":2},3],"empty":""}""");

        attributes["OLFACTORYFAMILY"].ShouldBe(["Ambery", "Woody"]);
        attributes["volume"].ShouldBe(["100"]);
        attributes["vegan"].ShouldBe(["true"]);
        attributes["mixed"].ShouldBe(["x", "3"]);
        attributes.ContainsKey("nested").ShouldBeFalse();
        attributes.ContainsKey("empty").ShouldBeFalse();
        ProductSnapshot.ParseAttributes(null).ShouldBeEmpty();
        ProductSnapshot.ParseAttributes("[]").ShouldBeEmpty();
    }

    [Fact]
    public void Snapshot_of_a_product_row()
    {
        var created = new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);
        var data = new ProductData
        {
            Sku = "SKU-1",
            Name = "Velvet Oud",
            Brand = "Aurel",
            Categories = ["Fragrance"],
            Price = 120,
            SalePrice = 99,
            IsActive = true,
            Attributes = """{"origin":"France"}""",
            ContentHash = "hash",
        };
        var product = new Product(Guid.NewGuid(), TenantId, "json", data, created);

        var snapshot = ProductSnapshot.From(product);

        snapshot.Id.ShouldBe(product.Id);
        snapshot.TenantId.ShouldBe(TenantId);
        snapshot.EffectivePrice.ShouldBe(99);
        snapshot.PublishedAt.ShouldBe(created);
        snapshot.Categories.ShouldBe(["Fragrance"]);
        snapshot.AttributeValues("Origin").ShouldBe(["France"]);
        snapshot.InStock.ShouldBeNull();
    }

    [Fact]
    public void Attribute_lookup_is_case_insensitive_whatever_dictionary_is_passed()
    {
        var snapshot = Product("A") with
        {
            Attributes = new Dictionary<string, IReadOnlyList<string>> { ["Material"] = ["Glass"] },
        };

        snapshot.AttributeValues("material").ShouldBe(["Glass"]);
        snapshot.AttributeValues("missing").ShouldBeEmpty();
    }
}
