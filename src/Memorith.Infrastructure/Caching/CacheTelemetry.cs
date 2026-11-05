using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Memorith.Infrastructure.Caching;

/// <summary>
/// Meter and activity source for the cache's own work (the Postgres cleanup). Register
/// <see cref="SourceName"/> with the OpenTelemetry tracer and meter providers (ServiceDefaults) to export them.
/// HybridCache itself reports through its own <c>Microsoft.Extensions.Caching.Hybrid</c> event source.
/// </summary>
public sealed class CacheTelemetry
{
    /// <summary>Name of both the <see cref="Meter"/> and the <see cref="ActivitySource"/>.</summary>
    public const string SourceName = "Memorith.Cache";

    public const string CleanupDeletedInstrument = "memorith.cache.cleanup.deleted";

    internal static readonly ActivitySource ActivitySource = new(SourceName);

    public CacheTelemetry(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);

        var meter = meterFactory.Create(SourceName); // owned and disposed by the factory
        CleanupDeleted = meter.CreateCounter<long>(CleanupDeletedInstrument, unit: "{entry}", description: "Expired cache_entry rows deleted by the cleanup service.");
    }

    public Counter<long> CleanupDeleted { get; }
}
