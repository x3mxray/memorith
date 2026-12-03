using System.Diagnostics.Metrics;
using System.Text.Json;
using Memorith.Core.Ai;
using Memorith.Core.Memory;
using Memorith.Core.Signals;
using Memorith.Core.Verticals;
using Memorith.Infrastructure.Ai;
using Memorith.Infrastructure.Extraction;
using Memorith.Infrastructure.Ingestion;
using Memorith.Infrastructure.Memory;
using Memorith.TestKit.Verticals;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Memorith.Evaluation.Extraction;

/// <summary>What one case produced.</summary>
/// <param name="Added">Facts created by the batch and still active at its end.</param>
/// <param name="RemovedIds">Ids of existing facts that are no longer active (superseded or erased).</param>
/// <param name="Candidates">Facts the model returned, before the guards.</param>
/// <param name="Filtered">Guard rejections by reason (sensitive, instruction, below_threshold, ...).</param>
/// <param name="Decisions">Write-cycle decisions as <c>action/reason</c>.</param>
/// <param name="PreFiltered">Texts the pre-filter skipped (no model call for them).</param>
/// <param name="Error">Set when the case failed (model error, unusable JSON).</param>
internal sealed record CaseOutcome(
    IReadOnlyList<ActualFact> Added,
    IReadOnlyList<string> RemovedIds,
    IReadOnlyList<ExtractedFact> Candidates,
    IReadOnlyDictionary<string, int> Filtered,
    IReadOnlyList<string> Decisions,
    int PreFiltered,
    string? Error);

/// <summary>
/// Runs one golden case through the production extraction path, minus the database: the pre-filter
/// (<see cref="ExtractionPreFilter"/>), <see cref="FactExtractor"/> (the same prompt file, schema and request
/// layout), the guards (<c>ExtractionProcessor.Guard</c>), embedding of the candidates, an in-memory stand-in for the
/// pgvector search (cosine similarity, <c>SimilarFacts</c> nearest at or above <c>AmbiguousSimilarity</c>),
/// <see cref="FactDecisionRules"/>, <see cref="FactConsolidator"/> for ambiguous cases, and the write cycle's
/// sequential apply (<c>FactWriteCycle.Resolve</c>, then the same ADD / UPDATE / DELETE / no-change effects on an
/// in-memory list of active facts).
/// </summary>
internal sealed class ExtractionCaseRunner
{
    private static readonly Guid TenantId = Guid.Parse("0e7a1a00-0000-4000-8000-00000000e7a1");
    private static readonly Guid GuestId = Guid.Parse("0e7a1a00-0000-4000-8000-0000000000a1");

    private readonly ExtractionOptions _options;
    private readonly FactExtractor _extractor;
    private readonly FactConsolidator _consolidator;
    private readonly FactEmbedder _embedder;
    private readonly ExtractionProcessor _processor;
    private readonly string _promptVersion;
    private readonly VerticalPack _pack;

    // Whether the prompt says who a fact is about (extraction.v3 and later); older prompts are scored without it.
    private readonly bool _reportsAbout;

    /// <param name="roles">The AI roles.</param>
    /// <param name="options">The extraction settings.</param>
    /// <param name="meters">Metrics.</param>
    /// <param name="pack">The vertical pack under test (its predicates, phrases, policy and prompt fragment).</param>
    /// <param name="promptVersion">The extraction prompt; null for the pack's own (<see cref="VerticalPack.ExtractionPrompt"/>).</param>
    public ExtractionCaseRunner(IAiRoleResolver roles, ExtractionOptions options, IMeterFactory meters, VerticalPack pack, string? promptVersion = null)
    {
        ArgumentNullException.ThrowIfNull(roles);
        ArgumentNullException.ThrowIfNull(pack);
        _options = options;
        _pack = pack;
        _promptVersion = promptVersion ?? pack.ExtractionPrompt;
        _reportsAbout = PromptLibrary.TakesFragment(_promptVersion);
        _extractor = new FactExtractor(roles);
        _consolidator = new FactConsolidator(roles);
        _embedder = new FactEmbedder(roles);
        _processor = new ExtractionProcessor(
            Options.Create(options),
            _extractor,
            _consolidator,
            _embedder,
            new FactWriteCycle(new MemoryTelemetry(meters), new FixedVerticalPackProvider(_pack)),
            new NoOpExtractionClassifier(),
            new FixedVerticalPackProvider(_pack),
            new ExtractionTelemetry(meters),
            TimeProvider.System,
            NullLogger<ExtractionProcessor>.Instance);
    }

    private FactSimilarityThresholds Thresholds => new(_options.DuplicateSimilarity, _options.AmbiguousSimilarity);

    public async Task<CaseOutcome> RunAsync(GoldenCase golden, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(golden);
        var log = CallLog.Current;
        var today = golden.Today ?? GoldenSet.DefaultToday;
        var now = new DateTimeOffset(today.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);

        // Existing facts, as the guest's active facts (most recent first, like the processor's query).
        var existing = golden.Existing
            .Select((e, i) => (Golden: e, Fact: Existing(e, now.AddDays(-30 + i))))
            .ToList();
        var ids = existing.ToDictionary(e => e.Fact.Id, e => e.Golden.Id);
        var active = existing.Select(e => e.Fact).OrderByDescending(f => f.UpdatedAt).ToList();

        // Pre-filter, exactly as the processor does it.
        var texts = new List<ShopperText>();
        var preFiltered = 0;
        foreach (var text in golden.Texts)
        {
            var trimmed = text.Text.Trim();
            if (!ExtractionPreFilter.IsWorthExtracting(trimmed, _pack.PreFilterPhrases))
            {
                preFiltered++;
                continue;
            }

            var cut = trimmed.Length > _options.MaxTextChars ? trimmed[.._options.MaxTextChars] : trimmed;
            texts.Add(new ShopperText(texts.Count + 1, Guid.CreateVersion7(now), Kind(text.Kind), cut));
        }

        if (texts.Count == 0)
        {
            return new CaseOutcome([], [], [], new Dictionary<string, int>(), [], preFiltered, null);
        }

        ExtractionOutput output;
        try
        {
            output = await _extractor.ExtractAsync(TenantId, _pack, texts, [.. active.Take(_options.MaxContextFacts)], now, cancellationToken, _promptVersion)
                .ConfigureAwait(false);
        }
        catch (ExtractionOutputException ex)
        {
            return new CaseOutcome([], [], [], new Dictionary<string, int>(), [], preFiltered, $"unusable answer: {ex.Message}");
        }

        // Guard reasons, for the report (Check is the per-fact half of Guard and has no side effects).
        var bySource = texts.ToDictionary(t => t.Number);
        var filtered = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var fact in output.Facts)
        {
            if (_processor.Check(fact, bySource, now, _pack.AboutOthers, out _) is { } reason)
            {
                filtered[reason] = filtered.GetValueOrDefault(reason) + 1;
            }
        }

        var candidates = _processor.Guard(output.Facts, texts, now, _pack.AboutOthers);
        if (candidates.Count == 0)
        {
            return new CaseOutcome([], [], output.Facts, filtered, [], preFiltered, null);
        }

        // Embeddings: the candidates (as production does, one call), and the existing facts (stored with their
        // embedding in production, so this call is setup and not part of the batch's cost).
        var candidateVectors = await _embedder.EmbedManyAsync(TenantId, [.. candidates.Select(c => c.Text)], cancellationToken).ConfigureAwait(false);
        if (active.Count > 0)
        {
            if (log is not null)
            {
                log.Setup = true;
            }

            var existingVectors = await _embedder.EmbedManyAsync(TenantId, [.. active.Select(f => f.Text)], cancellationToken).ConfigureAwait(false);
            if (log is not null)
            {
                log.Setup = false;
            }

            for (var i = 0; i < active.Count; i++)
            {
                active[i].SetEmbedding(existingVectors[i], now);
            }
        }

        // Plan: similar facts and rule decisions against the snapshot, consolidation for the ambiguous ones.
        var plan = new List<PlannedFact>(candidates.Count);
        var ambiguous = new List<AmbiguousCase>();
        for (var i = 0; i < candidates.Count; i++)
        {
            var hits = Search(active, candidateVectors[i]);
            plan.Add(new PlannedFact(candidates[i], candidateVectors[i], [.. hits.Select(h => new SimilarFactRef(h.Fact.Id, h.Score))], output.Actor));
            var decision = FactDecisionRules.Decide(candidates[i], active, hits, Thresholds, _pack.Predicates);
            if (decision.Action == FactAction.Ambiguous)
            {
                ambiguous.Add(new AmbiguousCase(i + 1, candidates[i], decision.Neighbours));
            }
        }

        if (ambiguous.Count > 0)
        {
            var verdicts = await _consolidator.DecideAsync(TenantId, ambiguous, cancellationToken).ConfigureAwait(false);
            foreach (var (number, verdict) in verdicts)
            {
                plan[number - 1] = plan[number - 1] with { Verdict = verdict };
            }
        }

        // Apply in order, like FactWriteCycle.ApplyAsync (each candidate sees the facts added before it).
        var decisions = new List<string>();
        var initial = active.Select(f => f.Id).ToHashSet();
        foreach (var item in plan)
        {
            var similar = item.Similar
                .Select(s => active.FirstOrDefault(f => f.Id == s.FactId) is { } fact ? new SimilarFact(fact, s.Score) : null)
                .OfType<SimilarFact>()
                .ToList();
            var decision = FactDecisionRules.Decide(item.Candidate, active, similar, Thresholds, _pack.Predicates);
            if (decision.Action == FactAction.Ambiguous)
            {
                (decision, _) = FactWriteCycle.Resolve(decision, item.Verdict, item.Actor);
            }

            decisions.Add($"{decision.Action.ToString().ToLowerInvariant()}/{decision.Reason}");
            var target = decision.Target;
            if (decision.Action == FactAction.Delete && target is not null)
            {
                active.Remove(target);
            }

            if (decision.AddsCandidate(item.Candidate))
            {
                if (decision.Action == FactAction.Update && target is not null)
                {
                    active.Remove(target);
                }

                active.Add(Added(item, now));
            }
        }

        var added = active.Where(f => !initial.Contains(f.Id)).Select(f => Actual(f, _reportsAbout)).ToList();
        var removed = initial.Where(id => active.All(f => f.Id != id)).Select(id => ids[id]).ToList();
        return new CaseOutcome(added, removed, output.Facts, filtered, decisions, preFiltered, null);
    }

    /// <summary>The in-memory stand-in for <c>FactSearch</c>: cosine similarity, at or above the ambiguous threshold, nearest first.</summary>
    private List<SimilarFact> Search(List<MemoryFact> active, ReadOnlyMemory<float> vector) =>
        [.. active
            .Where(f => f.Embedding is not null)
            .Select(f => new SimilarFact(f, Cosine(f.Embedding!.Value.Span, vector.Span)))
            .Where(s => s.Score >= _options.AmbiguousSimilarity)
            .OrderByDescending(s => s.Score)
            .Take(Math.Max(1, _options.SimilarFacts))];

    internal static double Cosine(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        double dot = 0, na = 0, nb = 0;
        for (var i = 0; i < Math.Min(a.Length, b.Length); i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }

        return na == 0 || nb == 0 ? 0 : dot / (Math.Sqrt(na) * Math.Sqrt(nb));
    }

    private static MemoryFact Existing(GoldenExistingFact e, DateTimeOffset at)
    {
        var type = Enum.Parse<FactType>(e.Type.Replace("_", string.Empty, StringComparison.Ordinal), ignoreCase: true);
        var candidate = FactCandidate.Create(type, e.Subject, e.Predicate, JsonSerializer.Serialize(e.Value), e.Text, e.Confidence);
        var fact = MemoryFact.CreateCandidate(
            Guid.CreateVersion7(at), TenantId, GuestId, type, candidate.Subject, candidate.Predicate, candidate.Value, candidate.Text,
            candidate.Confidence, FactSource.Extraction, at);
        fact.SetAbout(ExtractionProcessor.ParseAbout(e.About) ?? FactAbout.Self, e.AboutRelation);
        fact.Validate(at);
        fact.Activate(at);
        return fact;
    }

    private static MemoryFact Added(PlannedFact item, DateTimeOffset now)
    {
        var c = item.Candidate;
        var fact = MemoryFact.CreateCandidate(
            Guid.CreateVersion7(now), TenantId, GuestId, c.Type, c.Subject, c.Predicate, c.Value, c.Text, c.Confidence, FactSource.Extraction, now, c.ExpiresAt);
        fact.SetAbout(c.About, c.AboutRelation);
        fact.SetEmbedding(item.Embedding, now);
        fact.Validate(now);
        fact.Activate(now);
        return fact;
    }

    private static ActualFact Actual(MemoryFact f, bool reportsAbout) =>
        new(
            JsonNamingPolicy.SnakeCaseLower.ConvertName(f.Type.ToString()),
            f.Subject,
            f.Predicate,
            Unwrap(f.Value),
            f.Text,
            f.ExpiresAt is not null,
            reportsAbout ? JsonNamingPolicy.SnakeCaseLower.ConvertName(f.About.ToString()) : null,
            reportsAbout ? f.AboutRelation : null);

    private static string Unwrap(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.String ? document.RootElement.GetString()! : document.RootElement.GetRawText();
        }
        catch (JsonException)
        {
            return json;
        }
    }

    private static SignalKind Kind(string kind) => kind switch
    {
        "review" => SignalKind.Review,
        "support_note" => SignalKind.SupportNote,
        _ => SignalKind.Chat,
    };
}
