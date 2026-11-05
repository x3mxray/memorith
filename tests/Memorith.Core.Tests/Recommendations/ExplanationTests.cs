using Memorith.Core.Recommendations;
using Shouldly;
using static Memorith.TestKit.Recommendations.RecommendationTestData;

namespace Memorith.Core.Tests.Recommendations;

/// <summary>Snapshot-style tests: the exact text, template key and arguments for each explanation path.</summary>
public class ExplanationTests
{
    private static readonly RecommendationSettings Settings = RecommendationSettings.Default with
    {
        FilterableAttributes = ["olfactoryFamily"],
    };

    private static Explanation Explain(Candidate candidate, GuestProfile? profile = null, string? contextSku = null, RecommendationSettings? settings = null)
    {
        settings ??= Settings;
        var request = Request(profile, contextSku: contextSku, settings: settings);
        var ranked = RecommendationPipeline.Rank(request, [candidate], settings, Now, take: 1);
        ranked.Items.Count.ShouldBe(1, "the candidate must pass the filters");
        return ranked.Items[0].Explanation;
    }

    private static string Snapshot(Explanation e) =>
        $"{e.TemplateKey} | {string.Join(", ", e.Arguments.OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => $"{a.Key}={a.Value}"))} | {e.Text}";

    [Fact]
    public void Fact_affinity_uses_the_fact_label()
    {
        var profile = Profile(affinities: [new Affinity("brand", "nike", 0.9, AffinityOrigin.Fact, "Nike running shoes")]);

        Snapshot(Explain(Candidate(Product("A", brand: "Nike"), similarity: 0.2), profile))
            .ShouldBe("reason.preference | value=Nike running shoes | Because you prefer Nike running shoes");
    }

    [Fact]
    public void Fact_affinity_without_label_uses_the_products_spelling()
    {
        var profile = Profile(affinities: [new Affinity("olfactoryFamily", "ambery", 0.9, AffinityOrigin.Fact)]);
        var product = Product("A", attributes: new(StringComparer.OrdinalIgnoreCase) { ["olfactoryFamily"] = ["Ambery"] });

        Snapshot(Explain(Candidate(product), profile)).ShouldBe("reason.preference | value=Ambery | Because you prefer Ambery");
    }

    [Fact]
    public void Behaviour_brand_affinity()
    {
        var profile = Profile(affinities: [new Affinity("brand", "aurel", 0.8)]);

        Snapshot(Explain(Candidate(Product("A", brand: "Aurel")), profile)).ShouldBe("reason.brand | brand=Aurel | Because you like Aurel");
    }

    [Fact]
    public void Behaviour_category_affinity()
    {
        var profile = Profile(affinities: [new Affinity("category", "gift sets", 0.8)]);

        Snapshot(Explain(Candidate(Product("A", categories: ["Fragrance", "Gift Sets"])), profile))
            .ShouldBe("reason.category | category=Gift Sets | Because you often shop Gift Sets");
    }

    [Fact]
    public void Behaviour_product_affinity()
    {
        var profile = Profile(affinities: [new Affinity("sku", "A", 0.8)]);

        Snapshot(Explain(Candidate(Product("A", name: "Velvet Oud")), profile))
            .ShouldBe("reason.product | product=Velvet Oud | Because you showed interest in Velvet Oud");
    }

    [Fact]
    public void Price_band_affinity()
    {
        var profile = Profile(affinities: [new Affinity("priceBand", "50-100", 0.8)]);

        Snapshot(Explain(Candidate(Product("A", price: 75)), profile)).ShouldBe("reason.price_band | band=50-100 | In your usual price range");
    }

    [Fact]
    public void Behaviour_attribute_affinity()
    {
        var profile = Profile(affinities: [new Affinity("olfactoryFamily", "woody", 0.8)]);
        var product = Product("A", attributes: new(StringComparer.OrdinalIgnoreCase) { ["olfactoryFamily"] = ["Woody"] });

        Snapshot(Explain(Candidate(product), profile))
            .ShouldBe("reason.attribute | attribute=olfactoryFamily, value=Woody | Because you like Woody");
    }

    [Fact]
    public void Vector_similarity()
    {
        Snapshot(Explain(Candidate(Product("A"), similarity: 0.9))).ShouldBe("reason.similar |  | Matches your taste");
    }

    [Fact]
    public void Co_purchase_with_the_context_product()
    {
        var candidate = Candidate(Product("A"), CandidateSource.CoPurchase, coPurchase: 0.8, anchor: new ProductRef("PDP-1", "Amber Night"));

        Snapshot(Explain(candidate, contextSku: "PDP-1"))
            .ShouldBe("reason.bought_together | product=Amber Night | Often bought together with Amber Night");
    }

    [Fact]
    public void Co_purchase_with_a_past_order()
    {
        var candidate = Candidate(Product("A"), CandidateSource.CoPurchase, coPurchase: 0.8, anchor: new ProductRef("OLD-1"));

        Snapshot(Explain(candidate, contextSku: "PDP-1"))
            .ShouldBe("reason.complements_order | product=OLD-1 | Goes well with OLD-1 from your orders");
    }

    [Fact]
    public void Co_purchase_without_an_anchor()
    {
        Snapshot(Explain(Candidate(Product("A"), CandidateSource.CoPurchase, coPurchase: 0.3)))
            .ShouldBe("reason.frequently_bought |  | Often bought together");
    }

    [Fact]
    public void Recency_popularity_boost_and_default()
    {
        var weightsOnly = (ScoreFactor factor) => Settings with
        {
            Weights = new ScoringWeights(0, 0, 0, factor == ScoreFactor.Recency ? 1 : 0, factor == ScoreFactor.Popularity ? 1 : 0, factor == ScoreFactor.Boost ? 1 : 0),
            Boosts = [new BoostRule("brand", "Aurel", 1)],
        };
        var candidate = Candidate(Product("A", brand: "Aurel", publishedAt: Now), popularity: 10);

        Snapshot(Explain(candidate, settings: weightsOnly(ScoreFactor.Recency))).ShouldBe("reason.new |  | New arrival");
        Snapshot(Explain(candidate, settings: weightsOnly(ScoreFactor.Popularity))).ShouldBe("reason.popular |  | Popular right now");
        Snapshot(Explain(candidate, settings: weightsOnly(ScoreFactor.Boost))).ShouldBe("reason.featured |  | Featured");
        Snapshot(Explain(Candidate(Product("B")))).ShouldBe("reason.default |  | Recommended for you");
    }

    [Fact]
    public void The_highest_contribution_wins_not_the_highest_signal()
    {
        // Similarity 0.9 × 0.4 = 0.36 loses to affinity 0.8 × 0.6 = 0.48.
        var settings = Settings with { Weights = ScoringWeights.Default with { VectorSimilarity = 0.4, Affinity = 0.6 } };
        var profile = Profile(affinities: [new Affinity("brand", "Aurel", 0.8)]);
        var explanation = Explain(Candidate(Product("A", brand: "Aurel"), similarity: 0.9), profile, settings: settings);

        explanation.Factor.ShouldBe(ScoreFactor.Affinity);
        explanation.TemplateKey.ShouldBe(ExplanationTemplates.Brand);
    }

    [Fact]
    public void Tenant_templates_override_the_text_but_not_the_key()
    {
        var settings = Settings with
        {
            ExplanationTemplates = new Dictionary<string, string> { [ExplanationTemplates.Brand] = "Weil Sie {brand} mögen" },
        };
        var profile = Profile(affinities: [new Affinity("brand", "aurel", 0.8)]);

        Snapshot(Explain(Candidate(Product("A", brand: "Aurel")), profile, settings: settings))
            .ShouldBe("reason.brand | brand=Aurel | Weil Sie Aurel mögen");
    }

    [Fact]
    public void Render_leaves_unknown_placeholders_and_unknown_keys_alone()
    {
        ExplanationTemplates.Render("custom.key", new Dictionary<string, string>()).ShouldBe("custom.key");
        ExplanationTemplates.Render(
                ExplanationTemplates.Brand,
                new Dictionary<string, string> { ["brand"] = "X" },
                new Dictionary<string, string> { [ExplanationTemplates.Brand] = "{brand} and {missing} {unclosed" })
            .ShouldBe("X and {missing} {unclosed");
    }

    [Fact]
    public void Every_template_key_has_a_default_text()
    {
        var keys = typeof(ExplanationTemplates).GetFields()
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!)
            .ToList();

        keys.ShouldNotBeEmpty();
        keys.ShouldAllBe(k => ExplanationTemplates.Defaults.ContainsKey(k));
    }
}
