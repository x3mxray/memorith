using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Memorith.Core.Recommendations;

/// <summary>
/// The recommendation engine (architecture §5.2–5.3). The only place recommendation logic lives: the API (inline
/// compute on a cache miss), the Recommendation worker (session warm-up) and the admin playground all call it.
/// No LLM unless a slot opts in to the rerank hook.
/// </summary>
public interface IRecommendationEngine
{
    Task<RecommendationResult> RecommendAsync(RecommendationRequest request, CancellationToken cancellationToken = default);
}

/// <summary>
/// Candidates from every provider (in parallel) → merge → hard filters → scoring → explanations → optional rerank.
/// A provider that throws is reported in <see cref="RecommendationResult.ProviderFailures"/> and the run carries on
/// with the others (degraded mode). Stateless and thread-safe; register it as a singleton.
/// </summary>
public sealed class RecommendationEngine(
    IEnumerable<ICandidateProvider> providers,
    IRecommendationSettingsProvider settingsProvider,
    IRecommendationReranker? reranker = null,
    TimeProvider? timeProvider = null) : IRecommendationEngine
{
    private readonly ICandidateProvider[] _providers = [.. providers];
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    public async Task<RecommendationResult> RecommendAsync(RecommendationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Slot);
        var settings = request.Settings ?? settingsProvider.Get(request.TenantId, request.Slot);
        settings.Validate();
        ArgumentOutOfRangeException.ThrowIfLessThan(request.Limit, 1, nameof(request.Limit));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(request.Limit, settings.MaxLimit, nameof(request.Limit));

        using var activity = RecommendationTelemetry.Source.StartActivity("recommendations.recommend");
        activity?.SetTag(RecommendationTelemetry.TenantTag, request.TenantId.ToString("D"));
        activity?.SetTag(RecommendationTelemetry.SlotTag, request.Slot);

        var started = Stopwatch.GetTimestamp();
        var now = request.Now ?? _time.GetUtcNow();
        var (candidates, failures) = await GatherAsync(request, settings, cancellationToken).ConfigureAwait(false);
        var gathered = Stopwatch.GetTimestamp();

        var rerankWanted = request.Rerank ?? settings.Rerank.Enabled;
        var take = rerankWanted ? Math.Max(request.Limit, settings.Rerank.TopN) : request.Limit;
        var ranked = RecommendationPipeline.Rank(request, candidates, settings, now, take);

        var rerankStarted = Stopwatch.GetTimestamp();
        var (items, rerank) = rerankWanted
            ? await RerankAsync(request, settings, ranked.Items, cancellationToken).ConfigureAwait(false)
            : (ranked.Items, RerankOutcome.NotRequested);
        var finished = Stopwatch.GetTimestamp();

        var result = new RecommendationResult
        {
            TenantId = request.TenantId,
            Slot = request.Slot,
            Items = items.Count > request.Limit ? [.. items.Take(request.Limit)] : items,
            FilteredOut = ranked.FilteredOut,
            CandidateCount = candidates.Count,
            EligibleCount = ranked.EligibleCount,
            ProviderFailures = failures,
            Rerank = rerank,
            Settings = settings,
            ProfileHash = request.Profile?.ProfileHash,
            Timings = new RecommendationTimings(
                Stopwatch.GetElapsedTime(started, gathered),
                ranked.Filtering,
                ranked.Scoring,
                rerankWanted ? Stopwatch.GetElapsedTime(rerankStarted, finished) : TimeSpan.Zero,
                Stopwatch.GetElapsedTime(started, finished)),
        };

        RecommendationTelemetry.Record(result);
        activity?.SetTag("memorith.recommendations.candidates", result.CandidateCount);
        activity?.SetTag("memorith.recommendations.filtered_out", result.FilteredOut.Count);
        activity?.SetTag("memorith.recommendations.items", result.Items.Count);
        activity?.SetTag("memorith.recommendations.rerank", result.Rerank.Status.ToString());
        return result;
    }

    private async Task<(List<Candidate> Candidates, IReadOnlyList<CandidateProviderFailure> Failures)> GatherAsync(
        RecommendationRequest request, RecommendationSettings settings, CancellationToken cancellationToken)
    {
        var active = _providers.Where(p => settings.Candidates.For(p.Source) > 0).ToArray();
        var tasks = new Task<IReadOnlyList<Candidate>>[active.Length];
        for (var i = 0; i < active.Length; i++)
        {
            var query = new CandidateQuery(
                request.TenantId, request.Slot, request.Profile, request.ContextSku, settings.Candidates.For(active[i].Source), settings);
            tasks[i] = Call(active[i], query, cancellationToken);
        }

        List<IReadOnlyList<Candidate>> lists = [];
        List<CandidateProviderFailure> failures = [];
        for (var i = 0; i < tasks.Length; i++)
        {
            try
            {
                lists.Add(await tasks[i].ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                failures.Add(new CandidateProviderFailure(active[i].Name, ex.Message));
                RecommendationTelemetry.ProviderFailures.Add(1, new KeyValuePair<string, object?>("memorith.recommendations.provider", active[i].Name));
            }
        }

        return (CandidateMerger.Merge(lists), failures);
    }

    private static async Task<IReadOnlyList<Candidate>> Call(ICandidateProvider provider, CandidateQuery query, CancellationToken cancellationToken) =>
        await provider.GetCandidatesAsync(query, cancellationToken).ConfigureAwait(false);

    private async Task<(IReadOnlyList<RecommendedItem> Items, RerankOutcome Outcome)> RerankAsync(
        RecommendationRequest request, RecommendationSettings settings, IReadOnlyList<RecommendedItem> items, CancellationToken cancellationToken)
    {
        if (reranker is null)
        {
            return (items, RerankOutcome.Unavailable);
        }

        if (items.Count < 2)
        {
            return (items, new RerankOutcome(RerankStatus.Declined));
        }

        var top = items.Count > settings.Rerank.TopN ? items.Take(settings.Rerank.TopN).ToArray() : items;
        RerankResult? result;
        try
        {
            result = await reranker.RerankAsync(
                new RerankRequest(request.TenantId, request.Slot, request.Profile, request.ContextSku, top), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return (items, new RerankOutcome(RerankStatus.Failed, Error: ex.Message));
        }

        return result is null
            ? (items, new RerankOutcome(RerankStatus.Declined))
            : (ApplyOrder(items, top.Count, result.ProductIds), new RerankOutcome(RerankStatus.Applied, result));
    }

    /// <summary>Reorders the first <paramref name="headCount"/> items by <paramref name="order"/>; the tail keeps its place.</summary>
    internal static RecommendedItem[] ApplyOrder(IReadOnlyList<RecommendedItem> items, int headCount, IReadOnlyList<Guid> order)
    {
        var head = new List<RecommendedItem>(headCount);
        var used = new HashSet<Guid>();
        foreach (var id in order)
        {
            for (var i = 0; i < headCount; i++)
            {
                if (items[i].Product.Id == id && used.Add(id))
                {
                    head.Add(items[i]);
                    break;
                }
            }
        }

        for (var i = 0; i < headCount; i++)
        {
            if (!used.Contains(items[i].Product.Id))
            {
                head.Add(items[i]);
            }
        }

        var result = new RecommendedItem[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            result[i] = (i < headCount ? head[i] : items[i]) with { Rank = i + 1 };
        }

        return result;
    }
}

/// <summary>Spans and metrics of the engine (picked up by the <c>Memorith.*</c> wildcard in the service defaults).</summary>
public static class RecommendationTelemetry
{
    public const string Name = "Memorith.Recommendations";
    public const string TenantTag = "memorith.tenant_id";
    public const string SlotTag = "memorith.recommendations.slot";

    public static readonly ActivitySource Source = new(Name);

    private static readonly Meter Meter = new(Name);

    /// <summary>Whole engine run, candidate providers included (ms).</summary>
    public static readonly Histogram<double> Duration = Meter.CreateHistogram<double>(
        "memorith.recommendations.engine.duration", unit: "ms", description: "Recommendation engine run time.");

    public static readonly Counter<long> ProviderFailures = Meter.CreateCounter<long>(
        "memorith.recommendations.provider.failures", description: "Candidate provider calls that threw.");

    internal static void Record(RecommendationResult result) =>
        Duration.Record(
            result.Timings.Total.TotalMilliseconds,
            new KeyValuePair<string, object?>(TenantTag, result.TenantId.ToString("D")),
            new KeyValuePair<string, object?>(SlotTag, result.Slot));
}
