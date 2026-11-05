using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Memorith.Infrastructure.Memory;

/// <summary>
/// Meter and activity source for memory jobs (fact expiry). Exported by ServiceDefaults through the
/// <c>Memorith.*</c> source and meter patterns.
/// </summary>
public sealed class MemoryTelemetry
{
    /// <summary>Name of both the <see cref="Meter"/> and the <see cref="ActivitySource"/>.</summary>
    public const string SourceName = "Memorith.Memory";

    public const string FactsExpiredInstrument = "memorith.memory.facts.expired";

    internal static readonly ActivitySource ActivitySource = new(SourceName);

    public MemoryTelemetry(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);

        var meter = meterFactory.Create(SourceName); // owned and disposed by the factory
        FactsExpired = meter.CreateCounter<long>(FactsExpiredInstrument, unit: "{fact}", description: "Active facts moved to Expired by the expiry job.");
    }

    public Counter<long> FactsExpired { get; }
}
