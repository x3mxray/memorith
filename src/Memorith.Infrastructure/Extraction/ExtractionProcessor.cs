using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Memorith.Core.Ai;
using Memorith.Core.Guests;
using Memorith.Core.Ingestion;
using Memorith.Core.Memory;
using Memorith.Core.Messages;
using Memorith.Core.Signals;
using Memorith.Core.Verticals;
using Memorith.Infrastructure.Ingestion;
using Memorith.Infrastructure.Memory;
using Memorith.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Memorith.Infrastructure.Extraction;

/// <summary>
/// Hook for an optional cheap classifier after the heuristic pre-filter (architecture §4.3 step 2). The default
/// lets everything through.
/// </summary>
public interface IExtractionClassifier
{
    /// <summary>False when <paramref name="text"/> holds nothing worth remembering.</summary>
    ValueTask<bool> IsWorthExtractingAsync(Guid tenantId, string text, CancellationToken cancellationToken);
}

/// <summary>The default <see cref="IExtractionClassifier"/>: no classifier, everything passes.</summary>
public sealed class NoOpExtractionClassifier : IExtractionClassifier
{
    public ValueTask<bool> IsWorthExtractingAsync(Guid tenantId, string text, CancellationToken cancellationToken) => ValueTask.FromResult(true);
}

/// <summary>
/// The Extraction Worker's logic for one closed batch (architecture §4.3): load the batch's pending text signals,
/// pre-filter, extract candidates with the <c>Extraction</c> role, apply the guards (sensitive categories,
/// instructions, confidence), embed and search similar facts, decide by rules (the <c>Consolidation</c> role only
/// for ambiguous cases), then run <see cref="FactWriteCycle"/> under the guest lock. Called by
/// <see cref="ExtractionBatchReadyExtraction"/>, which wraps it in one transaction on the handler's
/// <see cref="MemorithDbContext"/>: the fact changes, the audit rows, the signal states and the returned
/// <see cref="MemoryChanged"/> (outbox) commit together or not at all.
/// </summary>
/// <remarks>
/// Idempotent: only signals still <c>pending</c> are extracted, so a redelivered batch does nothing. Model calls
/// happen before the guest lock is taken. A <see cref="BudgetExceededException"/> propagates: the transaction rolls
/// back, the batch stays as it was and Wolverine retries the message later (<c>Extraction:BudgetRetryDelay</c>).
/// </remarks>
public sealed partial class ExtractionProcessor(
    IOptions<ExtractionOptions> options,
    FactExtractor extractor,
    FactConsolidator consolidator,
    FactEmbedder embedder,
    FactWriteCycle writeCycle,
    IExtractionClassifier classifier,
    IVerticalPackProvider packs,
    ExtractionTelemetry telemetry,
    TimeProvider clock,
    ILogger<ExtractionProcessor> logger)
{
    private static readonly string Pending = SnakeCaseEnumConverter<ExtractionState>.ToDatabase(ExtractionState.Pending);
    private static readonly string Extracted = SnakeCaseEnumConverter<ExtractionState>.ToDatabase(ExtractionState.Extracted);
    private static readonly string Skipped = SnakeCaseEnumConverter<ExtractionState>.ToDatabase(ExtractionState.Skipped);

    private static readonly Dictionary<string, FactType> Types = Enum.GetValues<FactType>()
        .ToDictionary(t => JsonNamingPolicy.SnakeCaseLower.ConvertName(t.ToString()), StringComparer.OrdinalIgnoreCase);

    private ExtractionOptions Options => options.Value;

    private FactSimilarityThresholds Thresholds => new(Options.DuplicateSimilarity, Options.AmbiguousSimilarity);

    /// <summary>Handles one <see cref="ExtractionBatchReady"/> and returns the messages to publish with the transaction.</summary>
    public async Task<IReadOnlyList<object>> HandleAsync(ExtractionBatchReady message, MemorithDbContext db, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(db);
        using var activity = ExtractionTelemetry.ActivitySource.StartActivity("extraction.batch");
        activity?.SetTag("memorith.tenant_id", message.TenantId);
        activity?.SetTag("memorith.guest_id", message.GuestId);
        activity?.SetTag("memorith.batch.id", message.BatchId);
        try
        {
            var (outgoing, outcome) = await ProcessAsync(message, db, cancellationToken).ConfigureAwait(false);
            activity?.SetTag("memorith.extraction.outcome", outcome);
            telemetry.Batch(outcome);
            return outgoing;
        }
        catch (BudgetExceededException ex)
        {
            // Nothing is written (the transaction rolls back) and the message is retried later by Wolverine.
            telemetry.BudgetDeferred();
            activity?.SetTag("memorith.extraction.outcome", "budget_exceeded");
            LogBudgetExceeded(logger, message.BatchId, message.TenantId, ex.Message);
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw;
        }
    }

    private async Task<(IReadOnlyList<object> Outgoing, string Outcome)> ProcessAsync(
        ExtractionBatchReady message, MemorithDbContext db, CancellationToken ct)
    {
        var batch = await db.ExtractionBatches.AsNoTracking().FirstOrDefaultAsync(b => b.Id == message.BatchId, ct).ConfigureAwait(false);
        if (batch is null)
        {
            return ([], "missing");
        }

        if (batch.GuestId != message.GuestId)
        {
            // A merge moved the batch to another guest: extract it in that guest's partition.
            return ([message with { GuestId = batch.GuestId }], "forwarded");
        }

        if (batch.Status != ExtractionBatchStatus.Ready)
        {
            return ([], "not_ready");
        }

        var ids = batch.SignalIds.Union(message.SignalIds).ToList();
        var signals = await db.Signals.AsNoTracking()
            .Where(s => ids.Contains(s.Id) && s.GuestId == batch.GuestId && s.ExtractionState == ExtractionState.Pending)
            .OrderBy(s => s.OccurredAt)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (signals.Count == 0)
        {
            // Already extracted (a redelivery), or the signals were deferred again.
            return ([], "duplicate");
        }

        var tenantId = message.TenantId;
        var guestId = batch.GuestId;
        var guest = await db.Guests.AsNoTracking().FirstOrDefaultAsync(g => g.Id == guestId, ct).ConfigureAwait(false);
        if (guest?.MergedInto is not null)
        {
            // Merged away before the batch was handled: the merge moves the batch and its signals to the target and
            // publishes ExtractionBatchReady there while they are pending, so they are left pending here.
            LogGuestMerged(logger, message.BatchId, guestId);
            return ([], "guest_merged");
        }

        if (guest is null || guest.Status != GuestStatus.Active)
        {
            await MarkAsync(db, tenantId, [.. signals.Select(s => s.Id)], Skipped, ct).ConfigureAwait(false);
            return ([], "guest_inactive");
        }

        // Consent is checked again before extraction (§13): a recorded refusal stops it.
        var refused = await db.Consents.AnyAsync(
            c => c.GuestId == guestId && !c.Granted && (c.Purpose == ConsentPurpose.Personalization || c.Purpose == ConsentPurpose.Profiling),
            ct).ConfigureAwait(false);
        if (refused)
        {
            await MarkAsync(db, tenantId, [.. signals.Select(s => s.Id)], Skipped, ct).ConfigureAwait(false);
            return ([], "no_consent");
        }

        // Pre-filter: no model call for text with nothing worth remembering.
        var pack = packs.Get(tenantId);
        var texts = new List<ShopperText>();
        var skipped = new List<Guid>();
        foreach (var signal in signals)
        {
            var text = TextOf(signal.Payload);
            if (text is not null && ExtractionPreFilter.IsWorthExtracting(text, pack.PreFilterPhrases)
                && await classifier.IsWorthExtractingAsync(tenantId, text, ct).ConfigureAwait(false))
            {
                var cut = text.Length > Options.MaxTextChars ? text[..Options.MaxTextChars] : text;
                texts.Add(new ShopperText(texts.Count + 1, signal.Id, signal.Kind, cut));
            }
            else
            {
                skipped.Add(signal.Id);
            }
        }

        await MarkAsync(db, tenantId, [.. skipped], Skipped, ct).ConfigureAwait(false);
        if (texts.Count == 0)
        {
            return ([], "nothing_to_extract");
        }

        var now = clock.GetUtcNow();
        var active = await db.MemoryFacts.AsNoTracking()
            .Where(f => f.GuestId == guestId && f.Status == FactStatus.Active)
            .OrderByDescending(f => f.UpdatedAt)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var output = await extractor.ExtractAsync(tenantId, pack, texts, [.. active.Take(Options.MaxContextFacts)], now, ct).ConfigureAwait(false);
        telemetry.Candidates(output.Facts.Count);
        var candidates = Guard(output.Facts, texts, now, pack.AboutOthers);

        IReadOnlyList<Guid> changed = [];
        if (candidates.Count > 0)
        {
            var plan = await PlanAsync(db, tenantId, guestId, candidates, active, output.Actor, ct).ConfigureAwait(false);
            var result = await writeCycle.ApplyAsync(db, tenantId, guestId, plan, FactSource.Extraction, Thresholds, now, ct).ConfigureAwait(false);
            if (result is null)
            {
                if (await db.Guests.AsNoTracking().AnyAsync(g => g.Id == guestId && g.MergedInto != null, ct).ConfigureAwait(false))
                {
                    // Merged while the model was working: the target extracts the signals (see above).
                    LogGuestMerged(logger, message.BatchId, guestId);
                    return ([], "guest_merged");
                }

                // The guest stopped being active while the model was working.
                await MarkAsync(db, tenantId, [.. texts.Select(t => t.SignalId)], Skipped, ct).ConfigureAwait(false);
                return ([], "guest_inactive");
            }

            foreach (var applied in result.Applied)
            {
                var decidedBy = applied.Reason.StartsWith("consolidation", StringComparison.Ordinal) ? "consolidation" : "rules";
                telemetry.Decision(ActionTag(applied.Action), decidedBy);
            }

            changed = result.ChangedFactIds;
        }

        await MarkAsync(db, tenantId, [.. texts.Select(t => t.SignalId)], Extracted, ct).ConfigureAwait(false);
        LogExtracted(logger, message.BatchId, guestId, texts.Count, candidates.Count, changed.Count);
        return changed.Count == 0
            ? ([], "extracted")
            : ([new MemoryChanged(tenantId, guestId, MemoryChangeSource.Extraction, changed, now)], "extracted");
    }

    /// <summary>
    /// The guards (architecture §4.3 step 4): drops candidates that are malformed, in a sensitive category (by the
    /// model's own label or the keyword guard), read as an instruction, are below the confidence threshold or already
    /// expired, or are about someone else when the pack's policy is <see cref="AboutPolicy.Drop"/>; merges duplicates
    /// within the batch and keeps at most <see cref="ExtractionOptions.MaxCandidatesPerBatch"/>.
    /// </summary>
    internal List<FactCandidate> Guard(IReadOnlyList<ExtractedFact> facts, IReadOnlyList<ShopperText> texts, DateTimeOffset now, AboutPolicy aboutOthers)
    {
        var bySource = texts.ToDictionary(t => t.Number);
        var accepted = new List<FactCandidate>();
        foreach (var fact in facts)
        {
            var reason = Check(fact, bySource, now, aboutOthers, out var candidate);
            if (reason is not null)
            {
                telemetry.Filtered(reason);
                continue;
            }

            // The same fact from two texts of the batch: one candidate with both signals as evidence.
            var index = accepted.FindIndex(c => c.Subject == candidate!.Subject && c.Predicate == candidate.Predicate
                && c.Retracts == candidate.Retracts && c.About == candidate.About
                && string.Equals(c.AboutRelation, candidate.AboutRelation, StringComparison.Ordinal)
                && FactDecisionRules.SameValue(c.Value, candidate.Value));
            if (index >= 0)
            {
                var existing = accepted[index];
                accepted[index] = existing with
                {
                    Confidence = Math.Max(existing.Confidence, candidate!.Confidence),
                    SignalIds = [.. existing.SignalIds.Union(candidate.SignalIds)],
                };
                continue;
            }

            accepted.Add(candidate!);
        }

        if (accepted.Count > Options.MaxCandidatesPerBatch)
        {
            for (var i = Options.MaxCandidatesPerBatch; i < accepted.Count; i++)
            {
                telemetry.Filtered("over_limit");
            }

            accepted = [.. accepted.OrderByDescending(c => c.Confidence).Take(Options.MaxCandidatesPerBatch)];
        }

        return accepted;
    }

    /// <summary>One candidate through the guards: the rejection reason (telemetry tag), or null with the candidate.</summary>
    internal string? Check(ExtractedFact fact, Dictionary<int, ShopperText> bySource, DateTimeOffset now, AboutPolicy aboutOthers, out FactCandidate? candidate)
    {
        candidate = null;
        if (!bySource.TryGetValue(fact.Source, out var source)
            || string.IsNullOrWhiteSpace(fact.Type) || !Types.TryGetValue(fact.Type.Trim(), out var type)
            || string.IsNullOrWhiteSpace(fact.Subject) || string.IsNullOrWhiteSpace(fact.Predicate)
            || string.IsNullOrWhiteSpace(fact.Value) || string.IsNullOrWhiteSpace(fact.Text)
            || ParseAbout(fact.About) is not { } about)
        {
            return "invalid";
        }

        var label = fact.SensitiveCategory?.Trim();
        if ((!string.IsNullOrEmpty(label) && !string.Equals(label, "none", StringComparison.OrdinalIgnoreCase))
            || SensitiveCategories.Detect(fact.Text, fact.Subject, fact.Predicate, fact.Value) is not null
            || (fact.AboutRelation is not null && SensitiveCategories.Detect(fact.AboutRelation) is not null))
        {
            return "sensitive";
        }

        if (PromptInjectionGuard.LooksLikeInstruction(fact.Text, fact.Subject, fact.Predicate, fact.Value))
        {
            return "instruction";
        }

        if (double.IsNaN(fact.Confidence) || fact.Confidence < Options.MinConfidence)
        {
            return "below_threshold";
        }

        if (about != FactAbout.Self && aboutOthers == AboutPolicy.Drop)
        {
            return "about_others";
        }

        DateTimeOffset? expiresAt = null;
        if (!string.IsNullOrWhiteSpace(fact.ExpiresAt))
        {
            if (DateOnly.TryParse(fact.ExpiresAt.Trim(), CultureInfo.InvariantCulture, out var date))
            {
                // The model names the last day the intent holds: it expires at the end of that day (UTC).
                expiresAt = new DateTimeOffset(date.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            }
            else if (DateTimeOffset.TryParse(fact.ExpiresAt.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
            {
                expiresAt = at.ToUniversalTime();
            }

            if (expiresAt <= now)
            {
                return "expired";
            }
        }

        try
        {
            candidate = FactCandidate.Create(
                type,
                fact.Subject,
                fact.Predicate,
                JsonSerializer.Serialize(fact.Value.Trim()),
                fact.Text,
                Math.Min(fact.Confidence, 1.0),
                expiresAt,
                fact.Retracts,
                [source.SignalId]).WithAbout(about, fact.AboutRelation);
            return null;
        }
        catch (ArgumentException)
        {
            return "invalid";
        }
    }

    /// <summary>
    /// Embeds the candidates, finds similar active facts, decides by rules against the snapshot of active facts and
    /// sends only the ambiguous candidates to the <c>Consolidation</c> role. The write cycle re-checks all of it under
    /// the guest lock.
    /// </summary>
    private async Task<List<PlannedFact>> PlanAsync(
        MemorithDbContext db,
        Guid tenantId,
        Guid guestId,
        IReadOnlyList<FactCandidate> candidates,
        IReadOnlyList<MemoryFact> active,
        string actor,
        CancellationToken ct)
    {
        var embeddings = await embedder.EmbedManyAsync(tenantId, [.. candidates.Select(c => c.Text)], ct).ConfigureAwait(false);
        var predicates = packs.Get(tenantId).Predicates;
        var plan = new List<PlannedFact>(candidates.Count);
        var ambiguous = new List<AmbiguousCase>();
        for (var i = 0; i < candidates.Count; i++)
        {
            var hits = await FactSearch.SearchAsync(db, tenantId, guestId, embeddings[i], Math.Max(1, Options.SimilarFacts), Options.AmbiguousSimilarity, ct)
                .ConfigureAwait(false);
            var similar = hits.Select(h => new SimilarFact(h.Fact, h.Score)).ToList();
            plan.Add(new PlannedFact(candidates[i], embeddings[i], [.. hits.Select(h => new SimilarFactRef(h.Fact.Id, h.Score))], actor));

            var decision = FactDecisionRules.Decide(candidates[i], active, similar, Thresholds, predicates);
            if (decision.Action == FactAction.Ambiguous)
            {
                ambiguous.Add(new AmbiguousCase(i + 1, candidates[i], decision.Neighbours));
            }
        }

        if (ambiguous.Count > 0)
        {
            var verdicts = await consolidator.DecideAsync(tenantId, ambiguous, ct).ConfigureAwait(false);
            foreach (var (number, verdict) in verdicts)
            {
                plan[number - 1] = plan[number - 1] with { Verdict = verdict };
            }
        }

        return plan;
    }

    /// <summary>
    /// Who an extracted fact is about. Prompts before <c>extraction.v3</c> do not say (null): the guest. An unknown
    /// value makes the fact invalid.
    /// </summary>
    internal static FactAbout? ParseAbout(string? about) => about?.Trim().ToLowerInvariant() switch
    {
        null or "" or "self" => FactAbout.Self,
        "companion" => FactAbout.Companion,
        "other" => FactAbout.Other,
        _ => null,
    };

    private static string? TextOf(string payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(text.GetString())
                ? text.GetString()!.Trim()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task MarkAsync(MemorithDbContext db, Guid tenantId, Guid[] signalIds, string state, CancellationToken ct)
    {
        if (signalIds.Length == 0)
        {
            return;
        }

        await db.Database.ExecuteSqlAsync(
            $"UPDATE signal SET extraction_state = {state} WHERE tenant_id = {tenantId} AND id = ANY({signalIds}) AND extraction_state = {Pending}",
            ct).ConfigureAwait(false);
        telemetry.Signals(state == Extracted ? "extracted" : "skipped", signalIds.Length);
    }

    private static string ActionTag(FactAction action) => action switch
    {
        FactAction.Add => "add",
        FactAction.Update => "update",
        FactAction.Delete => "delete",
        _ => "none",
    };

    [LoggerMessage(Level = LogLevel.Information, Message = "Extraction batch {BatchId} deferred: AI budget of tenant {TenantId} exceeded ({Reason})")]
    private static partial void LogBudgetExceeded(ILogger logger, Guid batchId, Guid tenantId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Extraction batch {BatchId} left pending: guest {GuestId} was merged into another guest")]
    private static partial void LogGuestMerged(ILogger logger, Guid batchId, Guid guestId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Extraction batch {BatchId} of guest {GuestId}: {Texts} texts, {Candidates} candidates, {Changed} facts changed")]
    private static partial void LogExtracted(ILogger logger, Guid batchId, Guid guestId, int texts, int candidates, int changed);
}
