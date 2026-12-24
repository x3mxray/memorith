using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Memorith.Infrastructure.Insights;

/// <summary>Spans and metrics of the Insights recorder and reader. Exported by ServiceDefaults through the <c>Memorith.*</c> patterns.</summary>
public sealed class InsightsTelemetry
{
    /// <summary>Name of both the meter and the activity source.</summary>
    public const string SourceName = "Memorith.Insights";

    /// <summary>
    /// Recorder runs: tag <c>outcome</c> (recorded, unchanged, guest_inactive, synthetic) and <c>trigger</c> (the
    /// <c>MemoryChanged</c> source, or <c>backfill</c>).
    /// </summary>
    public const string RecordsInstrument = "memorith.insights.records";

    /// <summary>Insights API reads: tags <c>operation</c> (segments, trend) and <c>outcome</c> (ok, invalid).</summary>
    public const string ReadsInstrument = "memorith.insights.reads";

    /// <summary>Segments a read left out because they were below the minimum group size.</summary>
    public const string SuppressedInstrument = "memorith.insights.suppressed";

    public static readonly ActivitySource ActivitySource = new(SourceName);

    private readonly Counter<long> _records;
    private readonly Counter<long> _reads;
    private readonly Counter<long> _suppressed;

    public InsightsTelemetry(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(SourceName);
        _records = meter.CreateCounter<long>(RecordsInstrument, unit: "{run}", description: "Segment membership recordings, by outcome and trigger.");
        _reads = meter.CreateCounter<long>(ReadsInstrument, unit: "{request}", description: "Insights API reads, by operation and outcome.");
        _suppressed = meter.CreateCounter<long>(SuppressedInstrument, unit: "{segment}", description: "Segments left out of a read because they were below the minimum group size.");
    }

    internal void Record(string outcome, string trigger) =>
        _records.Add(1, new KeyValuePair<string, object?>("outcome", outcome), new KeyValuePair<string, object?>("trigger", trigger));

    public void Read(string operation, string outcome) =>
        _reads.Add(1, new KeyValuePair<string, object?>("operation", operation), new KeyValuePair<string, object?>("outcome", outcome));

    internal void Suppressed(string operation, int count)
    {
        if (count > 0)
        {
            _suppressed.Add(count, new KeyValuePair<string, object?>("operation", operation));
        }
    }
}
