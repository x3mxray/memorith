using System.Diagnostics;
using System.Diagnostics.Metrics;
using Memorith.Core.Signals;

namespace Memorith.Api.Events;

/// <summary>
/// Spans and metrics of event intake. The meter comes from <see cref="IMeterFactory"/>, so each host
/// (and each test host) gets its own instruments. ServiceDefaults subscribes to <c>Memorith.*</c>.
/// </summary>
public sealed class EventsTelemetry
{
    public const string Name = "Memorith.Events";

    /// <summary>Every event by outcome: tags <c>kind</c> and <c>outcome</c> (accepted, duplicate, dropped).</summary>
    public const string ReceivedInstrument = "memorith.events.received";

    /// <summary>Events dropped at intake: tags <c>kind</c> and <c>reason</c> (<c>no_consent</c>, <c>guest_erased</c>).</summary>
    public const string DroppedInstrument = "memorith.events.dropped";

    /// <summary>Events per request.</summary>
    public const string BatchSizeInstrument = "memorith.events.batch_size";

    internal static readonly ActivitySource ActivitySource = new(Name);

    private readonly Counter<long> _received;
    private readonly Counter<long> _dropped;
    private readonly Histogram<int> _batchSize;

    public EventsTelemetry(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(Name);
        _received = meter.CreateCounter<long>(ReceivedInstrument, unit: "{event}", description: "Events received, by kind and outcome.");
        _dropped = meter.CreateCounter<long>(DroppedInstrument, unit: "{event}", description: "Events dropped at intake, by kind and reason.");
        _batchSize = meter.CreateHistogram<int>(BatchSizeInstrument, unit: "{event}", description: "Events per POST /v1/events request.");
    }

    internal void RecordBatch(int size) => _batchSize.Record(size);

    internal void Record(SignalKind kind, EventOutcome outcome, string? reason)
    {
        // The resolved kind (an alias such as BOOKING is counted as ORDER), so the tag set stays small.
        var kindTag = new KeyValuePair<string, object?>("kind", EventKinds.Name(kind));
        _received.Add(1, kindTag, new KeyValuePair<string, object?>("outcome", OutcomeTag(outcome)));
        if (outcome == EventOutcome.Dropped)
        {
            _dropped.Add(1, kindTag, new KeyValuePair<string, object?>("reason", reason));
        }
    }

    private static string OutcomeTag(EventOutcome outcome) => outcome switch
    {
        EventOutcome.Accepted => "accepted",
        EventOutcome.Duplicate => "duplicate",
        _ => "dropped",
    };
}
