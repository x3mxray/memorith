using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Memorith.Infrastructure.Cdp;

/// <summary>
/// Spans and metrics of the CDP Sync Worker. Exported by ServiceDefaults through the <c>Memorith.*</c> patterns. The CDP
/// calls themselves report under <c>Memorith.Cdp</c>.
/// </summary>
public sealed class CdpSyncTelemetry
{
    /// <summary>Name of both the meter and the activity source.</summary>
    public const string SourceName = "Memorith.CdpSync";

    /// <summary>
    /// Sync runs: tag <c>outcome</c> (synced, unchanged, empty, no_target, failed (a sink threw or CDP didn't know the
    /// guest yet), guest_inactive, synthetic, no_sinks) and <c>trigger</c> (the <c>MemoryChanged</c> source, or <c>retry</c>).
    /// An erasure's clearing run has trigger <c>erasure</c> and outcome cleared, nothing_synced, no_target, not_configured
    /// or failed.
    /// </summary>
    public const string RunsInstrument = "memorith.cdp.sync.runs";

    /// <summary>Sink writes: tags <c>sink</c> and <c>outcome</c> (written, no_target, retry_later, failed).</summary>
    public const string WritesInstrument = "memorith.cdp.sync.writes";

    /// <summary>Failed syncs the retry timer found due and re-published.</summary>
    public const string RetriesInstrument = "memorith.cdp.sync.retries_due";

    internal static readonly ActivitySource ActivitySource = new(SourceName);

    private readonly Counter<long> _runs;
    private readonly Counter<long> _writes;
    private readonly Counter<long> _retries;

    public CdpSyncTelemetry(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(SourceName);
        _runs = meter.CreateCounter<long>(RunsInstrument, unit: "{sync}", description: "CDP trait syncs, by outcome and trigger.");
        _writes = meter.CreateCounter<long>(WritesInstrument, unit: "{write}", description: "CDP trait sink writes, by sink and outcome.");
        _retries = meter.CreateCounter<long>(RetriesInstrument, unit: "{sync}", description: "Failed CDP syncs published for a retry by the timer.");
    }

    internal void Run(string outcome, string trigger) =>
        _runs.Add(1, new KeyValuePair<string, object?>("outcome", outcome), new KeyValuePair<string, object?>("trigger", trigger));

    internal void Write(string sink, string outcome) =>
        _writes.Add(1, new KeyValuePair<string, object?>("sink", sink), new KeyValuePair<string, object?>("outcome", outcome));

    internal void RetriesDue(int count)
    {
        if (count > 0)
        {
            _retries.Add(count);
        }
    }
}
