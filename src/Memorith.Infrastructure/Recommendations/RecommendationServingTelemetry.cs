using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Memorith.Infrastructure.Recommendations;

/// <summary>
/// Spans and metrics of serving recommendations: the read path (<c>GET /v1/recommendations/{guestRef}</c>), the
/// session cache and the warm-up. The engine itself reports under <c>Memorith.Recommendations</c>. The meter comes
/// from <see cref="IMeterFactory"/>, so each host gets its own instruments; ServiceDefaults subscribes to
/// <c>Memorith.*</c>.
/// </summary>
public sealed class RecommendationServingTelemetry
{
    public const string Name = "Memorith.RecommendationServing";

    /// <summary>Span of one read request.</summary>
    public const string ReadSpan = "recommendations.read";

    /// <summary>Span of one <c>SessionStarted</c> warm-up (all slots).</summary>
    public const string WarmUpSpan = "recommendations.warmup";

    /// <summary>Span of one session-cache lookup (and compute on a miss) for one slot.</summary>
    public const string SessionSpan = "recommendations.session";

    /// <summary>Read requests: tags <c>source</c> (cache, computed, popular, unavailable) and <c>degraded</c>.</summary>
    public const string RequestsInstrument = "memorith.recommendations.read.requests";

    /// <summary>Read request time in ms (the §16 risk-1 target: p95 &lt; 150 ms on a cold miss): tag <c>source</c>.</summary>
    public const string DurationInstrument = "memorith.recommendations.read.duration";

    /// <summary>Items dropped by the live re-check: tag <c>reason</c> (a filter reason code, or <c>missing</c>).</summary>
    public const string FilteredInstrument = "memorith.recommendations.read.filtered";

    /// <summary>Session cache lookups: tags <c>caller</c> (read, warmup) and <c>result</c> (hit, miss, stale, degraded).</summary>
    public const string LookupsInstrument = "memorith.recommendations.session.lookups";

    /// <summary>Warm-up per slot: tag <c>outcome</c> (computed, fresh, degraded, no_profile).</summary>
    public const string WarmUpInstrument = "memorith.recommendations.warmup.slots";

    public const string TenantTag = "memorith.tenant_id";
    public const string GuestTag = "memorith.guest_id";
    public const string SlotTag = "memorith.recommendations.slot";
    public const string SourceTag = "memorith.recommendations.source";

    internal static readonly ActivitySource ActivitySource = new(Name);

    private readonly Counter<long> _requests;
    private readonly Histogram<double> _duration;
    private readonly Counter<long> _filtered;
    private readonly Counter<long> _lookups;
    private readonly Counter<long> _warmUp;

    public RecommendationServingTelemetry(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(Name);
        _requests = meter.CreateCounter<long>(RequestsInstrument, unit: "{request}", description: "Recommendation read requests, by source.");
        _duration = meter.CreateHistogram<double>(DurationInstrument, unit: "ms", description: "Recommendation read request time.");
        _filtered = meter.CreateCounter<long>(FilteredInstrument, unit: "{item}", description: "Items dropped by the live stock/price/active re-check.");
        _lookups = meter.CreateCounter<long>(LookupsInstrument, unit: "{lookup}", description: "Session cache lookups, by caller and result.");
        _warmUp = meter.CreateCounter<long>(WarmUpInstrument, unit: "{slot}", description: "Session warm-up per slot, by outcome.");
    }

    internal void Request(string source, bool degraded, TimeSpan elapsed)
    {
        _requests.Add(1, new KeyValuePair<string, object?>("source", source), new KeyValuePair<string, object?>("degraded", degraded));
        _duration.Record(elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("source", source));
    }

    internal void Filtered(string reason, int count)
    {
        if (count > 0)
        {
            _filtered.Add(count, new KeyValuePair<string, object?>("reason", reason));
        }
    }

    internal void Lookup(string caller, string result) =>
        _lookups.Add(1, new KeyValuePair<string, object?>("caller", caller), new KeyValuePair<string, object?>("result", result));

    internal void WarmUp(string outcome, int slots = 1) =>
        _warmUp.Add(slots, new KeyValuePair<string, object?>("outcome", outcome));
}
