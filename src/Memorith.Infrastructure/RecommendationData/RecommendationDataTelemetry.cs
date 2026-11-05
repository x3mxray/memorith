using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Memorith.Infrastructure.RecommendationData;

/// <summary>
/// Meter and activity source for the recommendation-data jobs (co-purchase and popular items). Exported by
/// ServiceDefaults through the <c>Memorith.*</c> source and meter patterns. Every instrument carries the
/// <c>memorith.tenant_id</c> tag.
/// </summary>
public sealed class RecommendationDataTelemetry
{
    /// <summary>Name of both the <see cref="Meter"/> and the <see cref="ActivitySource"/>.</summary>
    public const string SourceName = "Memorith.RecommendationData";

    public const string RunsInstrument = "memorith.reco_data.runs";
    public const string CoPurchaseRowsInstrument = "memorith.reco_data.co_purchase.rows";
    public const string PopularScopesInstrument = "memorith.reco_data.popular.scopes";
    public const string DurationInstrument = "memorith.reco_data.duration";

    internal static readonly ActivitySource ActivitySource = new(SourceName);

    public RecommendationDataTelemetry(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);

        var meter = meterFactory.Create(SourceName); // owned and disposed by the factory
        Runs = meter.CreateCounter<long>(RunsInstrument, unit: "{run}", description: "Recommendation-data runs per tenant (tag outcome = completed | skipped | failed).");
        CoPurchaseRows = meter.CreateCounter<long>(CoPurchaseRowsInstrument, unit: "{row}", description: "co_purchase rows written by a run (both directions of each kept pair).");
        PopularScopes = meter.CreateCounter<long>(PopularScopesInstrument, unit: "{scope}", description: "popular_items lists written by a run (global plus one per category).");
        Duration = meter.CreateHistogram<double>(DurationInstrument, unit: "s", description: "Duration of one job for one tenant (tag job = co_purchase | popular_items).");
    }

    public Counter<long> Runs { get; }

    public Counter<long> CoPurchaseRows { get; }

    public Counter<long> PopularScopes { get; }

    public Histogram<double> Duration { get; }

    internal static KeyValuePair<string, object?> Tenant(Guid tenantId) => new("memorith.tenant_id", tenantId.ToString());
}
