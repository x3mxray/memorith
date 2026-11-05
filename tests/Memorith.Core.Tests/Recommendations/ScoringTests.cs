using Memorith.Core.Recommendations;
using Shouldly;
using static Memorith.TestKit.Recommendations.RecommendationTestData;

namespace Memorith.Core.Tests.Recommendations;

public class ScoringTests
{
    private const double Tolerance = 1e-9;

    private static ScoringContext Context(
        IReadOnlyList<Candidate> candidates,
        GuestProfile? profile = null,
        RecommendationSettings? settings = null)
    {
        settings ??= RecommendationSettings.Default;
        var filters = new FilterContext(TenantId, profile, null, settings);
        return new ScoringContext(profile, settings, Now, candidates, filters.IsUsableField);
    }

    [Fact]
    public void Total_is_the_weighted_sum_of_the_signals()
    {
        var settings = RecommendationSettings.Default with
        {
            Weights = new ScoringWeights(VectorSimilarity: 0.4, Affinity: 0.3, CoPurchase: 0.2, Recency: 0.1, Popularity: 0.05, Boost: 0.5),
            RecencyHalfLife = TimeSpan.FromDays(10),
            Boosts = [new BoostRule("brand", "Aurel", 0.4)],
        };
        var profile = Profile(affinities: [new Affinity("brand", "aurel", 0.5)]);
        var a = Candidate(
            Product("A", brand: "Aurel", publishedAt: Now.AddDays(-10)),
            similarity: 0.8, coPurchase: 0.5, popularity: 30);
        var b = Candidate(Product("B"), coPurchase: 0.9, popularity: 60);

        var score = Scorer.Score(a, Context([a, b], profile, settings));

        score[ScoreFactor.VectorSimilarity].Signal.ShouldBe(0.8, Tolerance);
        score[ScoreFactor.Affinity].Signal.ShouldBe(0.5, Tolerance);
        score[ScoreFactor.CoPurchase].Signal.ShouldBe(0.5, Tolerance); // already 0..1, not normalized
        score[ScoreFactor.Recency].Signal.ShouldBe(0.5, Tolerance); // one half-life old
        score[ScoreFactor.Popularity].Signal.ShouldBe(0.5, Tolerance); // 30 / max 60
        score[ScoreFactor.Boost].Signal.ShouldBe(0.4, Tolerance);
        score.Total.ShouldBe((0.4 * 0.8) + (0.3 * 0.5) + (0.2 * 0.5) + (0.1 * 0.5) + (0.05 * 0.5) + (0.5 * 0.4), Tolerance);
        score.Components.Sum(c => c.Contribution).ShouldBe(score.Total, Tolerance);
        score.Components.Select(c => c.Factor).ShouldBe(Enum.GetValues<ScoreFactor>());
        score[ScoreFactor.Boost].Weight.ShouldBe(0.5);
    }

    [Fact]
    public void Vector_similarity_is_clamped_and_computed_from_embeddings_when_missing()
    {
        var profile = Profile(embedding: [1, 0, 0]);

        Scorer.VectorSignal(Candidate(Product("A"), similarity: 1.7), profile).ShouldBe(1);
        Scorer.VectorSignal(Candidate(Product("A"), similarity: -0.3), profile).ShouldBe(0);
        Scorer.VectorSignal(Candidate(Product("A")), profile).ShouldBe(0, "no similarity and no embedding");
        Scorer.VectorSignal(Candidate(Product("A")) with { Embedding = new float[] { 1, 1, 0 } }, profile)
            .ShouldBe(1 / Math.Sqrt(2), Tolerance);
        Scorer.VectorSignal(Candidate(Product("A")) with { Embedding = new float[] { 1, 1, 0 } }, profile: null).ShouldBe(0);
    }

    [Fact]
    public void Cosine_handles_mismatched_and_zero_vectors()
    {
        Scorer.Cosine([1, 0], [0, 1]).ShouldBe(0);
        Scorer.Cosine([1, 2, 3], [2, 4, 6]).ShouldBe(1, Tolerance);
        Scorer.Cosine([1, 0], [1, 0, 0]).ShouldBe(0);
        Scorer.Cosine([0, 0], [1, 0]).ShouldBe(0);
    }

    [Fact]
    public void Matching_affinities_combine_as_independent_evidence()
    {
        Affinity[] affinities =
        [
            new("brand", "Aurel", 0.5),
            new("category", "Woody", 0.6, AffinityOrigin.Fact, "woody scents"),
            new("brand", "Other", 0.9),
        ];
        var product = Product("A", brand: "AUREL", categories: ["Woody"]);

        var (signal, top) = Scorer.AffinitySignal(product, affinities);

        signal.ShouldBe(1 - (0.5 * 0.4), Tolerance);
        top.ShouldNotBeNull().Affinity.ShouldBe(affinities[1]);
        top.MatchedValue.ShouldBe("Woody");
    }

    [Fact]
    public void Affinity_scores_are_clamped_and_unusable_fields_ignored()
    {
        var settings = RecommendationSettings.Default with { FilterableAttributes = ["olfactoryFamily"] };
        var profile = Profile(affinities:
        [
            new Affinity("brand", "Aurel", 3.0),
            new Affinity("origin", "France", 0.9), // not filterable
            new Affinity("olfactoryFamily", "Ambery", 0.0), // zero: dropped
        ]);
        var candidate = Candidate(Product("A", brand: "Aurel", attributes: new(StringComparer.OrdinalIgnoreCase)
        {
            ["origin"] = ["France"],
            ["olfactoryFamily"] = ["Ambery"],
        }));
        var context = Context([candidate], profile, settings);

        context.Affinities.Count.ShouldBe(1);
        Scorer.Score(candidate, context)[ScoreFactor.Affinity].Signal.ShouldBe(1);
    }

    [Theory]
    [InlineData(30, "25-50", true)]
    [InlineData(25, "25-50", true)]
    [InlineData(50, "25-50", false)]
    [InlineData(400, "250+", true)]
    [InlineData(10, "250+", false)]
    [InlineData(10, "cheap", false)]
    public void Price_band_affinities_match_band_keys(int price, string band, bool matches)
    {
        ProductMatcher.InPriceBand(price, band).ShouldBe(matches);
        (ProductMatcher.Match(Product("A", price: price), "priceBand", band) is not null).ShouldBe(matches);
    }

    [Fact]
    public void Recency_halves_every_half_life_and_is_zero_when_unknown()
    {
        var halfLife = TimeSpan.FromDays(30);

        Scorer.RecencySignal(Now, Now, halfLife).ShouldBe(1);
        Scorer.RecencySignal(Now.AddDays(-60), Now, halfLife).ShouldBe(0.25, Tolerance);
        Scorer.RecencySignal(Now.AddDays(5), Now, halfLife).ShouldBe(1);
        Scorer.RecencySignal(null, Now, halfLife).ShouldBe(0);
    }

    [Fact]
    public void Boosts_add_up_and_are_clamped()
    {
        var product = Product("A", brand: "Aurel", categories: ["Gift Sets"]);

        Scorer.BoostSignal(product, [new BoostRule("brand", "aurel", 0.3), new BoostRule("category", "Gift Sets", 0.2)]).ShouldBe(0.5, Tolerance);
        Scorer.BoostSignal(product, [new BoostRule("brand", "Aurel", 0.8), new BoostRule("sku", "A", 0.8)]).ShouldBe(1);
        Scorer.BoostSignal(product, [new BoostRule("brand", "Aurel", -2)]).ShouldBe(-1);
        Scorer.BoostSignal(product, [new BoostRule("brand", "Other", 1)]).ShouldBe(0);
    }

    [Fact]
    public void Co_purchase_and_popularity_are_zero_without_any_positive_value()
    {
        var a = Candidate(Product("A"));
        var score = Scorer.Score(a, Context([a]));

        score[ScoreFactor.CoPurchase].Signal.ShouldBe(0);
        score[ScoreFactor.Popularity].Signal.ShouldBe(0);
        score.Total.ShouldBe(0);
    }

    [Fact]
    public void Co_purchase_weight_is_used_as_is_and_clamped()
    {
        var low = Candidate(Product("A"), coPurchase: 0.1);
        var high = Candidate(Product("B"), coPurchase: 3);
        var context = Context([low, high]);

        Scorer.Score(low, context)[ScoreFactor.CoPurchase].Signal.ShouldBe(0.1, Tolerance);
        Scorer.Score(high, context)[ScoreFactor.CoPurchase].Signal.ShouldBe(1);
    }

    [Fact]
    public void Pipeline_ranks_by_total_then_by_sku()
    {
        Candidate[] candidates =
        [
            Candidate(Product("C"), similarity: 0.5),
            Candidate(Product("A"), similarity: 0.9),
            Candidate(Product("B"), similarity: 0.5),
        ];

        var ranked = RecommendationPipeline.Rank(Request(), candidates, RecommendationSettings.Default, Now, take: 10);

        ranked.Items.Select(i => i.Product.Sku).ShouldBe(["A", "B", "C"]);
        ranked.Items.Select(i => i.Rank).ShouldBe([1, 2, 3]);
    }

    [Fact]
    public void Zero_weights_switch_a_factor_off()
    {
        var settings = RecommendationSettings.Default with { Weights = ScoringWeights.Default with { VectorSimilarity = 0 } };
        Candidate[] candidates = [Candidate(Product("A"), similarity: 1.0), Candidate(Product("B"), popularity: 5)];

        var ranked = RecommendationPipeline.Rank(Request(), candidates, settings, Now, take: 2);

        ranked.Items[0].Product.Sku.ShouldBe("B");
        ranked.Items[1].Score.Total.ShouldBe(0);
    }

    [Fact]
    public void Negative_or_non_finite_weights_are_rejected()
    {
        Should.Throw<ArgumentException>(() => (ScoringWeights.Default with { Affinity = -0.1 }).Validate());
        Should.Throw<ArgumentException>(() => (ScoringWeights.Default with { Boost = double.NaN }).Validate());
    }
}
