using Memorith.Core.Behaviour;

namespace Memorith.Core.Recommendations;

/// <summary>The factors of the score blend (architecture §5.2 step 3), in tie-break order for explanations.</summary>
public enum ScoreFactor
{
    /// <summary>Cosine similarity of product and profile embeddings, clamped to 0..1.</summary>
    VectorSimilarity,

    /// <summary>Matching profile affinities, combined as <c>1 − Π(1 − score)</c>.</summary>
    Affinity,

    /// <summary>Co-purchase weight, already 0..1 (cosine over order baskets, <c>ICoPurchaseStore</c>); clamped.</summary>
    CoPurchase,

    /// <summary><c>2^(−age / RecencyHalfLife)</c> of the product's publish time; 0 when unknown.</summary>
    Recency,

    /// <summary>Popularity divided by the largest among the candidates.</summary>
    Popularity,

    /// <summary>Sum of matching business boost rules, clamped to −1..1.</summary>
    Boost,

    /// <summary>Sum of the weights of the guest's fired fact-rule boosts that match the item, clamped to 0..1 (T3c.5).</summary>
    Rules,
}

/// <summary>A fired fact rule that boosted an item, and by how much (the sum of its matching boost weights).</summary>
public sealed record RuleHit(ProfileRule Rule, double Weight);

/// <summary>One factor's part of a score.</summary>
/// <param name="Signal">The normalized signal (0..1; boost −1..1).</param>
/// <param name="Weight">The configured weight.</param>
public sealed record ScoreComponent(ScoreFactor Factor, double Signal, double Weight)
{
    public double Contribution => Signal * Weight;
}

/// <summary>The profile affinity that matched a product most strongly.</summary>
/// <param name="MatchedValue">The product's own spelling of the matched value.</param>
public sealed record AffinityMatch(Affinity Affinity, string MatchedValue);

/// <summary>A per-item score: every factor's signal, weight and contribution, and the total.</summary>
public sealed record ScoreBreakdown(IReadOnlyList<ScoreComponent> Components, double Total, AffinityMatch? TopAffinity)
{
    public ScoreComponent this[ScoreFactor factor] => Components[(int)factor];

    /// <summary>The fact rules whose boosts matched the item, strongest first (for the playground and the inspector).</summary>
    public IReadOnlyList<RuleHit> FiredRules { get; init; } = [];
}

/// <summary>What scoring needs for one request: the usable affinities and the normalization maxima.</summary>
public sealed class ScoringContext
{
    public ScoringContext(
        GuestProfile? profile,
        RecommendationSettings settings,
        DateTimeOffset now,
        IReadOnlyList<Candidate> candidates,
        Func<string, bool> isUsableField)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(isUsableField);
        Profile = profile;
        Settings = settings;
        Now = now;
        Affinities = profile is null
            ? []
            : [.. profile.TopAffinities.Where(a => a.Score > 0 && !string.IsNullOrWhiteSpace(a.Value) && isUsableField(a.Field))];

        foreach (var candidate in candidates)
        {
            MaxPopularity = Math.Max(MaxPopularity, candidate.Popularity ?? 0);
        }
    }

    public GuestProfile? Profile { get; }

    public RecommendationSettings Settings { get; }

    public DateTimeOffset Now { get; }

    /// <summary>Positive affinities on promoted fields or filterable attributes.</summary>
    public IReadOnlyList<Affinity> Affinities { get; }

    /// <summary>The largest popularity among the eligible candidates (popularity scores have no fixed scale).</summary>
    public double MaxPopularity { get; }
}

/// <summary>The weighted blend: <c>total = Σ weight(factor) × signal(factor)</c>.</summary>
public static class Scorer
{
    public static ScoreBreakdown Score(Candidate candidate, ScoringContext context)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(context);
        var weights = context.Settings.Weights;
        var (affinity, top) = AffinitySignal(candidate.Product, context.Affinities);
        var (rules, hits) = RulesSignal(candidate.Product, context.Profile?.Filters.Rules ?? []);

        // In ScoreFactor order: the breakdown is indexed by the factor.
        ScoreComponent[] components =
        [
            new(ScoreFactor.VectorSimilarity, VectorSignal(candidate, context.Profile), weights.VectorSimilarity),
            new(ScoreFactor.Affinity, affinity, weights.Affinity),
            new(ScoreFactor.CoPurchase, Clamp01(candidate.CoPurchaseWeight ?? 0), weights.CoPurchase),
            new(ScoreFactor.Recency, RecencySignal(candidate.Product.PublishedAt, context.Now, context.Settings.RecencyHalfLife), weights.Recency),
            new(ScoreFactor.Popularity, Normalize(candidate.Popularity, context.MaxPopularity), weights.Popularity),
            new(ScoreFactor.Boost, BoostSignal(candidate.Product, context.Settings.Boosts), weights.Boost),
            new(ScoreFactor.Rules, rules, weights.Rules),
        ];

        var total = 0.0;
        foreach (var component in components)
        {
            total += component.Contribution;
        }

        return new ScoreBreakdown(components, total, top) { FiredRules = hits };
    }

    /// <summary>
    /// The fired fact rules' boosts that apply to the item's kind and match it: the signal is the sum of their weights,
    /// clamped to 0..1; the hits are per rule, strongest first (ties in rule order).
    /// </summary>
    public static (double Signal, IReadOnlyList<RuleHit> Hits) RulesSignal(ProductSnapshot product, IReadOnlyList<ProfileRule> rules)
    {
        ArgumentNullException.ThrowIfNull(product);
        ArgumentNullException.ThrowIfNull(rules);
        if (rules.Count == 0)
        {
            return (0, []);
        }

        List<RuleHit>? hits = null;
        var sum = 0.0;
        foreach (var rule in rules)
        {
            var weight = 0.0;
            foreach (var effect in rule.Effects)
            {
                if (effect.Type == Verticals.FactRuleEffectType.Boost && effect.AppliesTo(product.Kind) && effect.Matches(product))
                {
                    weight += effect.Weight;
                }
            }

            if (weight > 0)
            {
                (hits ??= []).Add(new RuleHit(rule, weight));
                sum += weight;
            }
        }

        return hits is null ? (0, []) : (Clamp01(sum), [.. hits.OrderByDescending(h => h.Weight)]);
    }

    /// <summary>The provider's similarity, or the cosine of the two embeddings; clamped to 0..1; 0 when unknown.</summary>
    public static double VectorSignal(Candidate candidate, GuestProfile? profile)
    {
        var similarity = candidate.VectorSimilarity;
        if (similarity is null && profile is { HasEmbedding: true } && !candidate.Embedding.IsEmpty)
        {
            similarity = Cosine(profile.Embedding.Span, candidate.Embedding.Span);
        }

        return Clamp01(similarity ?? 0);
    }

    /// <summary>
    /// Combines every matching affinity as independent evidence: <c>1 − Π(1 − score)</c>. Returns the strongest
    /// match for the explanation (the first one on a tie).
    /// </summary>
    public static (double Signal, AffinityMatch? Top) AffinitySignal(ProductSnapshot product, IReadOnlyList<Affinity> affinities)
    {
        var miss = 1.0;
        AffinityMatch? top = null;
        foreach (var affinity in affinities)
        {
            if (ProductMatcher.Match(product, affinity.Field, affinity.Value) is not { } matched)
            {
                continue;
            }

            var score = Clamp01(affinity.Score);
            miss *= 1 - score;
            if (top is null || score > Clamp01(top.Affinity.Score))
            {
                top = new AffinityMatch(affinity, matched);
            }
        }

        return (1 - miss, top);
    }

    /// <summary><c>2^(−age / halfLife)</c>; 1 for a future publish time, 0 when unknown.</summary>
    public static double RecencySignal(DateTimeOffset? publishedAt, DateTimeOffset now, TimeSpan halfLife) =>
        publishedAt is { } at ? Decay.Factor(now - at, halfLife) : 0;

    /// <summary>The sum of the matching rules' boosts, clamped to −1..1.</summary>
    public static double BoostSignal(ProductSnapshot product, IReadOnlyList<BoostRule> rules)
    {
        var sum = 0.0;
        foreach (var rule in rules)
        {
            if (ProductMatcher.Match(product, rule.Field, rule.Value) is not null)
            {
                sum += rule.Boost;
            }
        }

        return Math.Clamp(sum, -1, 1);
    }

    /// <summary>Cosine similarity of two vectors of the same length (0 when either is all zeros or the lengths differ).</summary>
    public static double Cosine(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length != b.Length || a.IsEmpty)
        {
            return 0;
        }

        double dot = 0, na = 0, nb = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }

        return na == 0 || nb == 0 ? 0 : dot / (Math.Sqrt(na) * Math.Sqrt(nb));
    }

    private static double Normalize(double? value, double max) =>
        value is { } v && max > 0 ? Clamp01(v / max) : 0;

    private static double Clamp01(double value) => double.IsNaN(value) ? 0 : Math.Clamp(value, 0, 1);
}
