using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Memorith.Infrastructure.Erasure;

/// <summary>Spans and metrics of GDPR erasure (T5.1). Exported by ServiceDefaults through the <c>Memorith.*</c> patterns.</summary>
public sealed class ErasureTelemetry
{
    /// <summary>Name of both the meter and the activity source.</summary>
    public const string SourceName = "Memorith.Erasure";

    /// <summary>Erasure requests: tag <c>outcome</c> (requested, already_pending, already_erased, not_found).</summary>
    public const string RequestsInstrument = "memorith.erasure.requests";

    /// <summary>
    /// Erasure runs in the Workers: tag <c>outcome</c> (completed, cdp_retry, already_completed, not_found) and, when
    /// completed, <c>cdp</c> (the <c>ErasureCdpOutcome</c>).
    /// </summary>
    public const string RunsInstrument = "memorith.erasure.runs";

    internal static readonly ActivitySource ActivitySource = new(SourceName);

    private readonly Counter<long> _requests;
    private readonly Counter<long> _runs;

    public ErasureTelemetry(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(SourceName);
        _requests = meter.CreateCounter<long>(RequestsInstrument, unit: "{request}", description: "GDPR erasure requests, by outcome.");
        _runs = meter.CreateCounter<long>(RunsInstrument, unit: "{run}", description: "GDPR erasure runs in the Workers, by outcome and CDP outcome.");
    }

    internal void Request(string outcome) => _requests.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    internal void Run(string outcome, string? cdp = null) =>
        _runs.Add(1, new KeyValuePair<string, object?>("outcome", outcome), new KeyValuePair<string, object?>("cdp", cdp));
}
