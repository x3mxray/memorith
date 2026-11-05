using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Memorith.Infrastructure.Extraction;

/// <summary>
/// Spans and metrics of the Extraction Worker. Exported by ServiceDefaults through the <c>Memorith.*</c> source
/// and meter patterns. Token counts and cost come from the AI pipeline (<c>Memorith.Ai</c>); the write cycle adds
/// <c>memorith.memory.facts.written</c> and the <c>memory.write_cycle</c> span.
/// </summary>
public sealed class ExtractionTelemetry
{
    /// <summary>Name of both the <see cref="Meter"/> and the <see cref="ActivitySource"/>.</summary>
    public const string SourceName = "Memorith.Extraction";

    /// <summary>
    /// Batches handled: tag <c>outcome</c> (extracted, nothing_to_extract, no_consent, guest_inactive, guest_merged,
    /// duplicate, forwarded, missing, not_ready).
    /// </summary>
    public const string BatchesInstrument = "memorith.extraction.batches";

    /// <summary>Signals finished: tag <c>outcome</c> (extracted, skipped).</summary>
    public const string SignalsInstrument = "memorith.extraction.signals";

    /// <summary>Candidate facts returned by the Extraction model, before the guards.</summary>
    public const string CandidatesInstrument = "memorith.extraction.candidates";

    /// <summary>
    /// Candidates dropped by the guards: tag <c>reason</c> (sensitive, below_threshold, instruction, invalid,
    /// over_limit, expired).
    /// </summary>
    public const string FilteredInstrument = "memorith.extraction.candidates.filtered";

    /// <summary>Write-cycle decisions: tags <c>action</c> (add, update, delete, none) and <c>decided_by</c> (rules, consolidation).</summary>
    public const string DecisionsInstrument = "memorith.extraction.decisions";

    /// <summary>Batches deferred because the tenant's AI budget was used up (retried later).</summary>
    public const string BudgetDeferredInstrument = "memorith.extraction.budget_deferred";

    internal static readonly ActivitySource ActivitySource = new(SourceName);

    private readonly Counter<long> _batches;
    private readonly Counter<long> _signals;
    private readonly Counter<long> _candidates;
    private readonly Counter<long> _filtered;
    private readonly Counter<long> _decisions;
    private readonly Counter<long> _budgetDeferred;

    public ExtractionTelemetry(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(SourceName);
        _batches = meter.CreateCounter<long>(BatchesInstrument, unit: "{batch}", description: "Extraction batches handled, by outcome.");
        _signals = meter.CreateCounter<long>(SignalsInstrument, unit: "{signal}", description: "Text signals finished by extraction, by outcome.");
        _candidates = meter.CreateCounter<long>(CandidatesInstrument, unit: "{fact}", description: "Candidate facts returned by the Extraction model.");
        _filtered = meter.CreateCounter<long>(FilteredInstrument, unit: "{fact}", description: "Candidate facts dropped by the guards, by reason.");
        _decisions = meter.CreateCounter<long>(DecisionsInstrument, unit: "{fact}", description: "Write-cycle decisions, by action and by who decided.");
        _budgetDeferred = meter.CreateCounter<long>(BudgetDeferredInstrument, unit: "{batch}", description: "Batches deferred because the tenant's daily AI budget was used up.");
    }

    internal void Batch(string outcome) => _batches.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    internal void Signals(string outcome, int count)
    {
        if (count > 0)
        {
            _signals.Add(count, new KeyValuePair<string, object?>("outcome", outcome));
        }
    }

    internal void Candidates(int count) => _candidates.Add(count);

    internal void Filtered(string reason) => _filtered.Add(1, new KeyValuePair<string, object?>("reason", reason));

    internal void Decision(string action, string decidedBy) =>
        _decisions.Add(1, new KeyValuePair<string, object?>("action", action), new KeyValuePair<string, object?>("decided_by", decidedBy));

    internal void BudgetDeferred() => _budgetDeferred.Add(1);
}
