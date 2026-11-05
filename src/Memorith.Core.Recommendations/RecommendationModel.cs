namespace Memorith.Core.Recommendations;

/// <summary>One engine run: who, which slot, how many, and in which context.</summary>
public sealed record RecommendationRequest
{
    public required Guid TenantId { get; init; }

    /// <summary>The placement, e.g. <c>home</c>, <c>pdp</c>, <c>cart</c>; selects the settings.</summary>
    public required string Slot { get; init; }

    /// <summary>How many items to return (1..<see cref="RecommendationSettings.MaxLimit"/>).</summary>
    public int Limit { get; init; } = 10;

    /// <summary>The product the guest is looking at (PDP) or the last cart item; never recommended itself.</summary>
    public string? ContextSku { get; init; }

    /// <summary>The guest's profile; null for a guest without one (popular and category candidates only).</summary>
    public GuestProfile? Profile { get; init; }

    /// <summary>Settings to use instead of the configured ones (admin playground weight overrides).</summary>
    public RecommendationSettings? Settings { get; init; }

    /// <summary>Turns the rerank step on or off regardless of the slot setting (admin playground).</summary>
    public bool? Rerank { get; init; }

    /// <summary>The time used for recency; null means the engine's clock.</summary>
    public DateTimeOffset? Now { get; init; }
}

/// <summary>A recommended product with its score breakdown and explanation.</summary>
/// <param name="Rank">1-based final position.</param>
/// <param name="EngineRank">1-based position by score, before any rerank.</param>
public sealed record RecommendedItem(
    int Rank,
    int EngineRank,
    ProductSnapshot Product,
    CandidateSource Sources,
    ScoreBreakdown Score,
    Explanation Explanation);

/// <summary>Wall-clock time of each stage.</summary>
public sealed record RecommendationTimings(TimeSpan Candidates, TimeSpan Filtering, TimeSpan Scoring, TimeSpan Rerank, TimeSpan Total);

/// <summary>
/// Everything an engine run produced: the ranked items, the filtered-out candidates with reasons, provider
/// failures, the rerank outcome, timings and the settings used. The read path serves <see cref="Items"/>; the admin
/// playground shows all of it.
/// </summary>
public sealed record RecommendationResult
{
    public required Guid TenantId { get; init; }

    public required string Slot { get; init; }

    public required IReadOnlyList<RecommendedItem> Items { get; init; }

    public IReadOnlyList<FilteredOutItem> FilteredOut { get; init; } = [];

    /// <summary>Distinct candidates after merging the providers' lists.</summary>
    public int CandidateCount { get; init; }

    /// <summary>Candidates that passed the hard filters (and were scored).</summary>
    public int EligibleCount { get; init; }

    public IReadOnlyList<CandidateProviderFailure> ProviderFailures { get; init; } = [];

    public RerankOutcome Rerank { get; init; } = RerankOutcome.NotRequested;

    public required RecommendationTimings Timings { get; init; }

    public required RecommendationSettings Settings { get; init; }

    /// <summary>The profile version used (null without a profile).</summary>
    public string? ProfileHash { get; init; }
}
