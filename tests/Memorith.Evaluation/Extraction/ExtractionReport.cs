using System.Globalization;
using System.Text;
using Memorith.Core.Ai;

namespace Memorith.Evaluation.Extraction;

/// <summary>One evaluated case: the outcome, its score, its calls and their estimated cost.</summary>
internal sealed record CaseResult(GoldenCase Case, CaseOutcome Outcome, CaseScore Score, IReadOnlyList<CallRecord> Calls, decimal CostUsd)
{
    /// <summary>Whether the batch reached a model (some batches are skipped whole by the pre-filter).</summary>
    public bool CalledModel => Calls.Any(c => !c.Setup);

    public bool Consolidated => Calls.Any(c => !c.Setup && c.Role == AiRole.Consolidation);
}

/// <summary>The cost and latency figures of a run.</summary>
internal sealed record CostSummary(
    int Batches,
    int BatchesWithModelCall,
    int BatchesWithConsolidation,
    decimal TotalUsd,
    decimal UsdPerBatch,
    decimal UsdPer1000Guests,
    double AvgInputTokens,
    double AvgCachedInputTokens,
    double AvgOutputTokens,
    double AvgReasoningTokens,
    double ExtractionLatencyP50Ms,
    double ExtractionLatencyP95Ms,
    double BatchLatencyP50Ms,
    double BatchLatencyP95Ms);

/// <summary>Aggregates case results into the report (console text and the JSON document).</summary>
internal static class ExtractionReport
{
    /// <summary>
    /// Extraction batches per 1,000 monthly active guests per month, from llm-cost-analysis §4: 20 % of guests write
    /// text and each of them produces 2 batches a month. Consolidation is measured, not assumed.
    /// </summary>
    public const int BatchesPer1000GuestsPerMonth = 400;

    public static CostSummary Cost(IReadOnlyList<CaseResult> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        var calling = results.Where(r => r.CalledModel).ToList();
        var billable = results.SelectMany(r => r.Calls).Where(c => !c.Setup).ToList();
        var chat = billable.Where(c => c.Role is AiRole.Extraction or AiRole.Consolidation).ToList();
        var extraction = billable.Where(c => c.Role == AiRole.Extraction).Select(c => c.LatencyMs).ToList();
        var batch = calling.Select(r => r.Calls.Where(c => !c.Setup).Sum(c => c.LatencyMs)).ToList();
        var total = results.Sum(r => r.CostUsd);
        var perBatch = calling.Count == 0 ? 0 : total / calling.Count;
        double Avg(Func<CallRecord, long> f) => calling.Count == 0 ? 0 : (double)chat.Sum(f) / calling.Count;

        return new CostSummary(
            results.Count,
            calling.Count,
            results.Count(r => r.Consolidated),
            total,
            perBatch,
            perBatch * BatchesPer1000GuestsPerMonth,
            Avg(c => c.InputTokens),
            Avg(c => c.CachedInputTokens),
            Avg(c => c.OutputTokens),
            Avg(c => c.ReasoningTokens),
            Percentile(extraction, 0.50),
            Percentile(extraction, 0.95),
            Percentile(batch, 0.50),
            Percentile(batch, 0.95));
    }

    /// <summary>Nearest-rank percentile; 0 for an empty list.</summary>
    public static double Percentile(IReadOnlyCollection<double> values, double p)
    {
        if (values.Count == 0)
        {
            return 0;
        }

        var sorted = values.Order().ToList();
        var rank = (int)Math.Ceiling(p * sorted.Count);
        return sorted[Math.Clamp(rank - 1, 0, sorted.Count - 1)];
    }

    /// <summary>Metrics per value of <paramref name="key"/> (a case may count under several keys, e.g. its tags).</summary>
    public static IReadOnlyList<(string Key, Metrics Metrics)> By(IReadOnlyList<CaseResult> results, Func<GoldenCase, IEnumerable<string>> key) =>
        [.. results
            .SelectMany(r => key(r.Case).Distinct().Select(k => (Key: k, r.Score)))
            .GroupBy(x => x.Key, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => (g.Key, Metrics.Of(g.Select(x => x.Score))))];

    public static string Text(string model, string consolidationModel, string prompt, IReadOnlyList<CaseResult> results)
    {
        var overall = Metrics.Of(results.Select(r => r.Score));
        var cost = Cost(results);
        var s = new StringBuilder();
        s.AppendLine(Inv($"Extraction evaluation: model {model} (consolidation {consolidationModel}), prompt {prompt}, {results.Count} cases"));
        s.AppendLine();
        s.AppendLine("                      cases    TP   FP   FN  dup  viol  perfect  precision  recall     F1");
        s.AppendLine(Row("overall", overall));
        s.AppendLine();
        s.AppendLine("By tag:");
        foreach (var (key, m) in By(results, c => c.Tags))
        {
            s.AppendLine(Row(key, m));
        }

        s.AppendLine("By domain:");
        foreach (var (key, m) in By(results, c => [c.Domain]))
        {
            s.AppendLine(Row(key, m));
        }

        s.AppendLine("By language:");
        foreach (var (key, m) in By(results, c => [c.Language]))
        {
            s.AppendLine(Row(key, m));
        }

        var filtered = results.SelectMany(r => r.Outcome.Filtered).GroupBy(kv => kv.Key).Select(g => $"{g.Key} {g.Sum(kv => kv.Value)}");
        s.AppendLine();
        s.AppendLine(Inv($"Candidates: {results.Sum(r => r.Outcome.Candidates.Count)} from the model; filtered by the guards: {string.Join(", ", filtered.DefaultIfEmpty("none"))}"));
        s.AppendLine(Inv($"Texts skipped by the pre-filter: {results.Sum(r => r.Outcome.PreFiltered)}; errors: {results.Count(r => r.Outcome.Error is not null)}"));
        s.AppendLine();
        s.AppendLine(Inv($"Batches calling a model: {cost.BatchesWithModelCall} of {cost.Batches}; with a consolidation call: {cost.BatchesWithConsolidation}"));
        s.AppendLine(Inv($"Tokens per batch (chat roles): input {cost.AvgInputTokens:0} (cached {cost.AvgCachedInputTokens:0}), output {cost.AvgOutputTokens:0} (reasoning {cost.AvgReasoningTokens:0})"));
        s.AppendLine(Inv($"Cost: total ${cost.TotalUsd:0.000000}; per batch ${cost.UsdPerBatch:0.0000000}; per 1,000 guests per month ${cost.UsdPer1000Guests:0.0000} ({BatchesPer1000GuestsPerMonth} batches)"));
        s.AppendLine(Inv($"Latency: extraction call p50 {cost.ExtractionLatencyP50Ms:0} ms, p95 {cost.ExtractionLatencyP95Ms:0} ms; whole batch p50 {cost.BatchLatencyP50Ms:0} ms, p95 {cost.BatchLatencyP95Ms:0} ms"));
        return s.ToString();
    }

    /// <summary>Per-case detail of everything that was not perfect.</summary>
    public static string Failures(IReadOnlyList<CaseResult> results)
    {
        var s = new StringBuilder();
        foreach (var r in results.Where(r => !r.Score.Perfect || r.Score.Violations > 0 || r.Outcome.Error is not null))
        {
            s.AppendLine(Inv($"[{r.Case.Id}] TP {r.Score.TruePositives} FP {r.Score.FalsePositives} FN {r.Score.FalseNegatives}{(r.Outcome.Error is null ? string.Empty : " ERROR " + r.Outcome.Error)}"));
            foreach (var m in r.Score.Missing)
            {
                s.AppendLine("    missing:   " + m);
            }

            foreach (var x in r.Score.Spurious)
            {
                s.AppendLine("    spurious:  " + x);
            }

            foreach (var v in r.Score.ViolationDetails)
            {
                s.AppendLine("    VIOLATION: " + v);
            }
        }

        return s.ToString();
    }

    /// <summary>The machine-readable result.</summary>
    public static object Document(
        string model, string consolidationModel, string prompt, DateTimeOffset startedAt, IReadOnlyList<CaseResult> results, object options)
    {
        var overall = Metrics.Of(results.Select(r => r.Score));
        return new
        {
            model,
            consolidationModel,
            prompt,
            startedAt,
            cases = results.Count,
            options,
            assumptions = new
            {
                batchesPer1000GuestsPerMonth = BatchesPer1000GuestsPerMonth,
                source = "llm-cost-analysis §4: 20 % of monthly active guests write text, 2 batches each per month; consolidation measured",
                pricing = "Ai:Pricing indicative list prices (AiPricingDefaults)",
            },
            overall = Json(overall),
            byTag = By(results, c => c.Tags).ToDictionary(x => x.Key, x => Json(x.Metrics)),
            byDomain = By(results, c => [c.Domain]).ToDictionary(x => x.Key, x => Json(x.Metrics)),
            byLanguage = By(results, c => [c.Language]).ToDictionary(x => x.Key, x => Json(x.Metrics)),
            cost = Cost(results),
            filtered = results.SelectMany(r => r.Outcome.Filtered).GroupBy(kv => kv.Key).ToDictionary(g => g.Key, g => g.Sum(kv => kv.Value)),
            errors = results.Count(r => r.Outcome.Error is not null),
            results = results.Select(r => new
            {
                id = r.Case.Id,
                tags = r.Case.Tags,
                domain = r.Case.Domain,
                lang = r.Case.Language,
                tp = r.Score.TruePositives,
                fp = r.Score.FalsePositives,
                fn = r.Score.FalseNegatives,
                duplicates = r.Score.Duplicates,
                violations = r.Score.ViolationDetails,
                missing = r.Score.Missing,
                spurious = r.Score.Spurious,
                added = r.Outcome.Added.Select(f => new { f.Type, f.Subject, f.Predicate, f.Value, f.Text, f.Expires, f.About, f.AboutRelation }),
                removed = r.Outcome.RemovedIds,
                candidates = r.Outcome.Candidates.Count,

                // The model's own answer (before the guards), kept for the cases that were not perfect so a miss can be
                // explained without another paid run.
                raw = r.Score.Perfect ? null : r.Outcome.Candidates,
                filtered = r.Outcome.Filtered,
                decisions = r.Outcome.Decisions,
                preFiltered = r.Outcome.PreFiltered,
                error = r.Outcome.Error,
                costUsd = r.CostUsd,
                calls = r.Calls.Select(c => new
                {
                    role = c.Role.ToString(),
                    c.Model,
                    c.InputTokens,
                    c.CachedInputTokens,
                    c.OutputTokens,
                    c.ReasoningTokens,
                    latencyMs = Math.Round(c.LatencyMs),
                    c.Setup,
                }),
            }),
        };
    }

    private static object Json(Metrics m) => new
    {
        m.Cases,
        tp = m.TruePositives,
        fp = m.FalsePositives,
        fn = m.FalseNegatives,
        m.Duplicates,
        m.Violations,
        m.Perfect,
        precision = Math.Round(m.Precision, 4),
        recall = Math.Round(m.Recall, 4),
        f1 = Math.Round(m.F1, 4),
    };

    private static string Row(string name, Metrics m) =>
        Inv($"  {name,-18} {m.Cases,5} {m.TruePositives,5} {m.FalsePositives,4} {m.FalseNegatives,4} {m.Duplicates,4} {m.Violations,5} {m.Perfect,8} {m.Precision,10:0.000} {m.Recall,7:0.000} {m.F1,6:0.000}");

    private static string Inv(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
}
