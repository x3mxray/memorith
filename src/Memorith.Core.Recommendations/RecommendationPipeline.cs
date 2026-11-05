using System.Diagnostics;

namespace Memorith.Core.Recommendations;

/// <summary>The output of <see cref="RecommendationPipeline.Rank"/>.</summary>
/// <param name="Items">The best <c>take</c> eligible items, ranked, with breakdown and explanation.</param>
/// <param name="EligibleCount">How many candidates passed the filters.</param>
public sealed record RankedCandidates(
    IReadOnlyList<RecommendedItem> Items,
    IReadOnlyList<FilteredOutItem> FilteredOut,
    int EligibleCount,
    TimeSpan Filtering,
    TimeSpan Scoring);

/// <summary>
/// The I/O-free part of the engine (architecture §5.2 steps 2–4): hard filters, weighted scoring, ranking and
/// template explanations over already merged candidates. Synchronous and allocation-light; this is what the
/// benchmark measures.
/// </summary>
public static class RecommendationPipeline
{
    /// <param name="candidates">Merged candidates (one per product, see <see cref="CandidateMerger"/>).</param>
    /// <param name="take">How many of the best items to explain and return.</param>
    public static RankedCandidates Rank(
        RecommendationRequest request,
        IReadOnlyList<Candidate> candidates,
        RecommendationSettings settings,
        DateTimeOffset now,
        int take)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentOutOfRangeException.ThrowIfNegative(take);

        var started = Stopwatch.GetTimestamp();
        var filterContext = new FilterContext(request.TenantId, request.Profile, request.ContextSku, settings);
        var eligible = new List<Candidate>(candidates.Count);
        var filteredOut = new List<FilteredOutItem>();
        foreach (var candidate in candidates)
        {
            if (HardFilters.Check(candidate.Product, filterContext) is { } reason)
            {
                filteredOut.Add(new FilteredOutItem(candidate.Product, candidate.Sources, reason));
            }
            else
            {
                eligible.Add(candidate);
            }
        }

        var filtered = Stopwatch.GetTimestamp();
        var scoringContext = new ScoringContext(request.Profile, settings, now, eligible, filterContext.IsUsableField);
        var scored = new (Candidate Candidate, ScoreBreakdown Score)[eligible.Count];
        for (var i = 0; i < eligible.Count; i++)
        {
            scored[i] = (eligible[i], Scorer.Score(eligible[i], scoringContext));
        }

        // Best first; ties by SKU so the order is deterministic.
        Array.Sort(scored, static (a, b) =>
        {
            var byScore = b.Score.Total.CompareTo(a.Score.Total);
            return byScore != 0 ? byScore : string.CompareOrdinal(a.Candidate.Product.Sku, b.Candidate.Product.Sku);
        });

        var count = Math.Min(take, scored.Length);
        var items = new RecommendedItem[count];
        for (var i = 0; i < count; i++)
        {
            var (candidate, score) = scored[i];
            var explanation = ExplanationBuilder.Build(candidate, score, filterContext.ContextSku, settings);
            items[i] = new RecommendedItem(i + 1, i + 1, candidate.Product, candidate.Sources, score, explanation);
        }

        var done = Stopwatch.GetTimestamp();
        return new RankedCandidates(
            items,
            filteredOut,
            eligible.Count,
            Stopwatch.GetElapsedTime(started, filtered),
            Stopwatch.GetElapsedTime(filtered, done));
    }
}
