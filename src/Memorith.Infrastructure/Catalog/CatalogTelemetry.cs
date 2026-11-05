using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Memorith.Infrastructure.Catalog;

/// <summary>
/// Meter and activity source for the catalog sync. Exported by ServiceDefaults through the <c>Memorith.*</c>
/// source and meter patterns. Every instrument carries the <c>memorith.tenant_id</c> tag.
/// </summary>
public sealed class CatalogTelemetry
{
    /// <summary>Name of both the <see cref="Meter"/> and the <see cref="ActivitySource"/>.</summary>
    public const string SourceName = "Memorith.Catalog";

    public const string UpsertedInstrument = "memorith.catalog.products.upserted";
    public const string UnchangedInstrument = "memorith.catalog.products.unchanged";
    public const string FailedInstrument = "memorith.catalog.products.failed";
    public const string RemovedInstrument = "memorith.catalog.products.removed";
    public const string EmbeddedInstrument = "memorith.catalog.products.embedded";
    public const string EmbeddingDeferredInstrument = "memorith.catalog.products.embedding_deferred";
    public const string DurationInstrument = "memorith.catalog.sync.duration";

    internal static readonly ActivitySource ActivitySource = new(SourceName);

    public CatalogTelemetry(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);

        var meter = meterFactory.Create(SourceName); // owned and disposed by the factory
        Upserted = meter.CreateCounter<long>(UpsertedInstrument, unit: "{product}", description: "Products created or changed by a catalog sync (tag change = created | updated).");
        Unchanged = meter.CreateCounter<long>(UnchangedInstrument, unit: "{product}", description: "Products whose content hash was unchanged.");
        Failed = meter.CreateCounter<long>(FailedInstrument, unit: "{product}", description: "Source records skipped because they could not be read or mapped.");
        Removed = meter.CreateCounter<long>(RemovedInstrument, unit: "{product}", description: "Products deactivated because a full sync no longer found them.");
        Embedded = meter.CreateCounter<long>(EmbeddedInstrument, unit: "{product}", description: "Products (re-)embedded through the Embedding role.");
        EmbeddingDeferred = meter.CreateCounter<long>(EmbeddingDeferredInstrument, unit: "{product}", description: "Products left un-embedded for the next run (budget exceeded or provider failure).");
        Duration = meter.CreateHistogram<double>(DurationInstrument, unit: "s", description: "Duration of a catalog sync run.");
    }

    public Counter<long> Upserted { get; }

    public Counter<long> Unchanged { get; }

    public Counter<long> Failed { get; }

    public Counter<long> Removed { get; }

    public Counter<long> Embedded { get; }

    public Counter<long> EmbeddingDeferred { get; }

    public Histogram<double> Duration { get; }

    internal static KeyValuePair<string, object?> Tenant(Guid tenantId) => new("memorith.tenant_id", tenantId.ToString());
}
