namespace Memorith.Core.Recommendations;

/// <summary>
/// The effective settings for one tenant and slot, resolved from <see cref="RecommendationOptions"/> by an
/// <see cref="IRecommendationSettingsProvider"/>. Immutable, so the admin playground can override any part with
/// <c>with</c> and pass it in <see cref="RecommendationRequest.Settings"/>.
/// </summary>
public sealed record RecommendationSettings
{
    public static RecommendationSettings Default { get; } = new();

    public ScoringWeights Weights { get; init; } = ScoringWeights.Default;

    public CandidateLimits Candidates { get; init; } = CandidateLimits.Default;

    /// <summary>Half-life of the recency factor: a product published one half-life ago scores 0.5.</summary>
    public TimeSpan RecencyHalfLife { get; init; } = TimeSpan.FromDays(30);

    /// <summary>Largest <see cref="RecommendationRequest.Limit"/> accepted.</summary>
    public int MaxLimit { get; init; } = 50;

    /// <summary>Filter out SKUs the guest already bought (except in <see cref="ConsumableCategories"/>).</summary>
    public bool ExcludeAlreadyBought { get; init; } = true;

    /// <summary>Categories whose products may be bought again, so the already-bought filter skips them.</summary>
    public IReadOnlyList<string> ConsumableCategories { get; init; } = [];

    /// <summary>Tenant catalog visibility: products in these categories are never recommended.</summary>
    public IReadOnlyList<string> HiddenCategories { get; init; } = [];

    /// <summary>Tenant catalog visibility: these SKUs are never recommended.</summary>
    public IReadOnlyList<string> HiddenSkus { get; init; } = [];

    /// <summary>
    /// Attributes that profile exclusions and affinities may refer to (ADR-0014, <c>Catalog:FilterableAttributes</c>).
    /// An exclusion or affinity on any other attribute is ignored.
    /// </summary>
    public IReadOnlyList<string> FilterableAttributes { get; init; } = [];

    /// <summary>Attributes that hold a product's available sizes, checked against the profile's sizes.</summary>
    public IReadOnlyList<string> SizeAttributes { get; init; } = ["size", "sizes"];

    /// <summary>Business boosts (positive) and demotions (negative); their sum is clamped to −1..1.</summary>
    public IReadOnlyList<BoostRule> Boosts { get; init; } = [];

    /// <summary>The optional LLM rerank of the top items (opt-in per slot; off by default).</summary>
    public RerankSettings Rerank { get; init; } = RerankSettings.Disabled;

    /// <summary>
    /// Explanation templates that replace the built-in English ones, by key (see <see cref="ExplanationTemplates"/>),
    /// e.g. to localize or reword them per tenant.
    /// </summary>
    public IReadOnlyDictionary<string, string> ExplanationTemplates { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// The item kinds the slot recommends (<c>destination</c>, <c>hotel</c>; T3c.4). Empty means every kind, and an
    /// item without a kind passes only then.
    /// </summary>
    public IReadOnlyList<string> Kinds { get; init; } = [];

    /// <summary>
    /// An item attribute that links an item to the request's context item, e.g. a hotel's <c>destinationId</c>. When
    /// set and the request has a context, only items whose attribute holds the context item's id are eligible, and
    /// the <see cref="CandidateSource.Related"/> provider proposes them.
    /// </summary>
    public string? ContextRelation { get; init; }

    /// <summary>Throws <see cref="ArgumentException"/> when a value is out of range.</summary>
    public void Validate()
    {
        Weights.Validate();
        Candidates.Validate();
        if (RecencyHalfLife <= TimeSpan.Zero)
        {
            throw new ArgumentException("RecencyHalfLife must be positive.", nameof(RecencyHalfLife));
        }

        if (MaxLimit < 1)
        {
            throw new ArgumentException("MaxLimit must be at least 1.", nameof(MaxLimit));
        }

        if (Rerank.TopN < 1)
        {
            throw new ArgumentException("Rerank.TopN must be at least 1.", nameof(Rerank));
        }

        foreach (var rule in Boosts)
        {
            if (string.IsNullOrWhiteSpace(rule.Field) || string.IsNullOrWhiteSpace(rule.Value) || !double.IsFinite(rule.Boost))
            {
                throw new ArgumentException($"Boost rule '{rule.Field}={rule.Value}' needs a field, a value and a finite boost.", nameof(Boosts));
            }
        }
    }
}

/// <summary>
/// Weights of the score blend: <c>total = Σ weight × signal</c>, every signal in 0..1 (boost in −1..1). Weights are
/// not normalized, so totals compare only within one settings version.
/// </summary>
/// <param name="Rules">Fact-rule boosts (T3c.5); a profile without fired rules adds nothing.</param>
public sealed record ScoringWeights(
    double VectorSimilarity,
    double Affinity,
    double CoPurchase,
    double Recency,
    double Popularity,
    double Boost,
    double Rules = 0.30)
{
    public static ScoringWeights Default { get; } = new(
        VectorSimilarity: 0.40,
        Affinity: 0.25,
        CoPurchase: 0.15,
        Recency: 0.05,
        Popularity: 0.05,
        Boost: 0.10,
        Rules: 0.30);

    public double For(ScoreFactor factor) => factor switch
    {
        ScoreFactor.VectorSimilarity => VectorSimilarity,
        ScoreFactor.Affinity => Affinity,
        ScoreFactor.CoPurchase => CoPurchase,
        ScoreFactor.Recency => Recency,
        ScoreFactor.Popularity => Popularity,
        ScoreFactor.Boost => Boost,
        ScoreFactor.Rules => Rules,
        _ => throw new ArgumentOutOfRangeException(nameof(factor), factor, null),
    };

    public void Validate()
    {
        foreach (var factor in Enum.GetValues<ScoreFactor>())
        {
            var weight = For(factor);
            if (!double.IsFinite(weight) || weight < 0)
            {
                throw new ArgumentException($"The {factor} weight must be a finite number ≥ 0.", nameof(ScoringWeights));
            }
        }
    }
}

/// <summary>The most candidates asked of each kind of provider (about 200 in total, architecture §5.2).</summary>
/// <param name="Related">Items related to the context item (only for a slot with a context relation).</param>
public sealed record CandidateLimits(int Vector, int CoPurchase, int Category, int Popular, int Related = 40)
{
    public static CandidateLimits Default { get; } = new(Vector: 120, CoPurchase: 40, Category: 40, Popular: 20, Related: 40);

    /// <summary>The limit for a provider of <paramref name="source"/>; 0 skips the provider.</summary>
    public int For(CandidateSource source) => source switch
    {
        CandidateSource.Vector => Vector,
        CandidateSource.CoPurchase => CoPurchase,
        CandidateSource.Category => Category,
        CandidateSource.Popular => Popular,
        CandidateSource.Related => Related,
        _ => throw new ArgumentOutOfRangeException(nameof(source), source, "A provider has exactly one source."),
    };

    public void Validate()
    {
        if (Vector < 0 || CoPurchase < 0 || Category < 0 || Popular < 0 || Related < 0)
        {
            throw new ArgumentException("Candidate limits cannot be negative.", nameof(CandidateLimits));
        }
    }
}

/// <summary>
/// Adds <see cref="Boost"/> to the boost signal of products whose <see cref="Field"/> (see <see cref="ProductFields"/>,
/// or any attribute) equals <see cref="Value"/> (trimmed, case-insensitive). Negative values demote.
/// </summary>
public sealed record BoostRule(string Field, string Value, double Boost);

/// <param name="Enabled">Whether the slot runs the rerank hook (when one is registered).</param>
/// <param name="TopN">How many of the top items are sent to the reranker.</param>
public sealed record RerankSettings(bool Enabled, int TopN)
{
    public static RerankSettings Disabled { get; } = new(false, 30);
}
