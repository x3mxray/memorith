namespace Memorith.Core.Recommendations;

/// <summary>
/// Optional hook to reorder the top items, e.g. with an LLM (the <c>Rerank</c> role, T3.6). Runs only for slots with
/// <see cref="RerankSettings.Enabled"/>, only when an implementation is registered, and never on the read path's
/// cache hits. The engine works fully without it. An implementation owns its own caching (by profile hash plus
/// candidates), timeout and budget handling; returning null or throwing keeps the engine order.
/// </summary>
public interface IRecommendationReranker
{
    ValueTask<RerankResult?> RerankAsync(RerankRequest request, CancellationToken cancellationToken);
}

/// <param name="Items">The engine's top <see cref="RerankSettings.TopN"/> items, best first.</param>
public sealed record RerankRequest(
    Guid TenantId,
    string Slot,
    GuestProfile? Profile,
    string? ContextSku,
    IReadOnlyList<RecommendedItem> Items);

/// <summary>
/// The reranker's order. Ids not among the request's items are ignored; items it leaves out keep their engine order
/// after the ones it ranked.
/// </summary>
public sealed record RerankResult(IReadOnlyList<Guid> ProductIds)
{
    public string? Model { get; init; }

    public long? InputTokens { get; init; }

    public long? OutputTokens { get; init; }

    public decimal? EstimatedCostUsd { get; init; }

    public bool FromCache { get; init; }
}

public enum RerankStatus
{
    /// <summary>The slot does not opt in to rerank.</summary>
    NotRequested,

    /// <summary>The slot opts in, but no reranker is registered.</summary>
    Unavailable,

    /// <summary>The reranker's order was applied.</summary>
    Applied,

    /// <summary>The reranker returned null (e.g. budget exhausted); engine order kept.</summary>
    Declined,

    /// <summary>The reranker threw; engine order kept.</summary>
    Failed,
}

/// <summary>What happened to the rerank step (shown in the playground with tokens and cost).</summary>
public sealed record RerankOutcome(RerankStatus Status, RerankResult? Result = null, string? Error = null)
{
    public static RerankOutcome NotRequested { get; } = new(RerankStatus.NotRequested);

    public static RerankOutcome Unavailable { get; } = new(RerankStatus.Unavailable);
}
