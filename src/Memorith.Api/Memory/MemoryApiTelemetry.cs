using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Memorith.Api.Memory;

/// <summary>
/// Spans and metrics of the Memory API endpoints. The meter comes from <see cref="IMeterFactory"/>, so each
/// host (and each test host) gets its own instruments. ServiceDefaults subscribes to <c>Memorith.*</c>.
/// </summary>
public sealed class MemoryApiTelemetry
{
    public const string Name = "Memorith.MemoryApi";

    /// <summary>
    /// Every Memory API request by result: tags <c>operation</c> (list, add, delete, search) and
    /// <c>outcome</c> (ok, added, unchanged, erased, already_erased, guest_not_found, fact_not_found,
    /// not_erasable, no_consent, sensitive_category, invalid, ai_unavailable).
    /// </summary>
    public const string RequestsInstrument = "memorith.memory_api.requests";

    /// <summary>Hits per search request.</summary>
    public const string SearchHitsInstrument = "memorith.memory_api.search.hits";

    internal static readonly ActivitySource ActivitySource = new(Name);

    private readonly Counter<long> _requests;
    private readonly Histogram<int> _searchHits;

    public MemoryApiTelemetry(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(Name);
        _requests = meter.CreateCounter<long>(RequestsInstrument, unit: "{request}", description: "Memory API requests, by operation and outcome.");
        _searchHits = meter.CreateHistogram<int>(SearchHitsInstrument, unit: "{fact}", description: "Facts returned per POST /v1/guests/{guestRef}/search.");
    }

    internal void Record(Activity? activity, string operation, string outcome)
    {
        activity?.SetTag("memorith.memory.outcome", outcome);
        _requests.Add(1, new KeyValuePair<string, object?>("operation", operation), new KeyValuePair<string, object?>("outcome", outcome));
    }

    internal void RecordSearchHits(int hits) => _searchHits.Record(hits);
}
