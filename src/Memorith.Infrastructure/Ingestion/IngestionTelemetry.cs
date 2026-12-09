using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Memorith.Infrastructure.Ingestion;

/// <summary>
/// Spans and metrics of the Ingestion Worker. Exported by ServiceDefaults through the <c>Memorith.*</c>
/// source and meter patterns. Wolverine adds its own span per handled message around these.
/// </summary>
public sealed class IngestionTelemetry
{
    /// <summary>Name of both the <see cref="Meter"/> and the <see cref="ActivitySource"/>.</summary>
    public const string SourceName = "Memorith.Ingestion";

    /// <summary>Signals handled: tags <c>kind</c> and <c>outcome</c> (processed, duplicate, forwarded, skipped).</summary>
    public const string SignalsInstrument = "memorith.ingestion.signals";

    public const string SessionsStartedInstrument = "memorith.ingestion.sessions.started";

    /// <summary>Batches closed: tags <c>reason</c> (max_signals, max_age, session_end, merge) and <c>outcome</c> (ready, parked).</summary>
    public const string BatchesClosedInstrument = "memorith.ingestion.batches.closed";

    /// <summary>Parked batches released to extraction: tag <c>trigger</c> (return, identity, order, merge).</summary>
    public const string BatchesReleasedInstrument = "memorith.ingestion.batches.released";

    /// <summary>Identities linked to a guest: tag <c>kind</c>.</summary>
    public const string IdentitiesLinkedInstrument = "memorith.ingestion.identities.linked";

    public const string MergesInstrument = "memorith.ingestion.merges";

    /// <summary>
    /// Facts carried over by merges: tag <c>action</c>, what the write cycle did on the target (add, update, delete,
    /// none for a fact it already held, kept_newer when the target's own fact was stated later).
    /// </summary>
    public const string MergedFactsInstrument = "memorith.ingestion.merges.facts";

    /// <summary>Behaviour scores that rose through their threshold: tag <c>dimension</c>.</summary>
    public const string ThresholdsCrossedInstrument = "memorith.ingestion.thresholds.crossed";

    internal static readonly ActivitySource ActivitySource = new(SourceName);

    private readonly Counter<long> _signals;
    private readonly Counter<long> _sessionsStarted;
    private readonly Counter<long> _batchesClosed;
    private readonly Counter<long> _batchesReleased;
    private readonly Counter<long> _identitiesLinked;
    private readonly Counter<long> _merges;
    private readonly Counter<long> _mergedFacts;
    private readonly Counter<long> _thresholdsCrossed;

    public IngestionTelemetry(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(SourceName);
        _signals = meter.CreateCounter<long>(SignalsInstrument, unit: "{signal}", description: "Signals handled by the Ingestion Worker, by kind and outcome.");
        _sessionsStarted = meter.CreateCounter<long>(SessionsStartedInstrument, unit: "{session}", description: "Sessions started (SessionStarted published).");
        _batchesClosed = meter.CreateCounter<long>(BatchesClosedInstrument, unit: "{batch}", description: "Extraction batches closed, by reason and outcome.");
        _batchesReleased = meter.CreateCounter<long>(BatchesReleasedInstrument, unit: "{batch}", description: "Parked (OnReturn) batches released to extraction, by trigger.");
        _identitiesLinked = meter.CreateCounter<long>(IdentitiesLinkedInstrument, unit: "{identity}", description: "Further identities linked to guests, by kind.");
        _merges = meter.CreateCounter<long>(MergesInstrument, unit: "{merge}", description: "Guests merged into another guest.");
        _mergedFacts = meter.CreateCounter<long>(MergedFactsInstrument, unit: "{fact}", description: "Facts carried over to the merge target, by what the write cycle did with them.");
        _thresholdsCrossed = meter.CreateCounter<long>(ThresholdsCrossedInstrument, unit: "{score}", description: "Behaviour scores that rose through their threshold, by dimension.");
    }

    internal void Signal(string kind, string outcome) =>
        _signals.Add(1, new KeyValuePair<string, object?>("kind", kind), new KeyValuePair<string, object?>("outcome", outcome));

    internal void SessionStarted() => _sessionsStarted.Add(1);

    internal void BatchClosed(string reason, string outcome) =>
        _batchesClosed.Add(1, new KeyValuePair<string, object?>("reason", reason), new KeyValuePair<string, object?>("outcome", outcome));

    internal void BatchReleased(string trigger) => _batchesReleased.Add(1, new KeyValuePair<string, object?>("trigger", trigger));

    internal void IdentityLinked(string kind) => _identitiesLinked.Add(1, new KeyValuePair<string, object?>("kind", kind));

    internal void Merged() => _merges.Add(1);

    internal void MergedFact(string action) => _mergedFacts.Add(1, new KeyValuePair<string, object?>("action", action));

    internal void ThresholdCrossed(string dimension) => _thresholdsCrossed.Add(1, new KeyValuePair<string, object?>("dimension", dimension));
}
