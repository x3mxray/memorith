using System.Diagnostics.Metrics;

namespace Memorith.Infrastructure.Ai;

/// <summary>
/// Meter and activity source for model calls. Register <see cref="SourceName"/> with the
/// OpenTelemetry tracer and meter providers (ServiceDefaults) to export them.
/// </summary>
public sealed class AiTelemetry
{
    /// <summary>Name of both the <see cref="Meter"/> and the activity source used by <c>UseOpenTelemetry</c>.</summary>
    public const string SourceName = "Memorith.Ai";

    public const string TokensInstrument = "memorith.ai.tokens";
    public const string CostInstrument = "memorith.ai.cost_usd";

    public const string RoleTag = "role";
    public const string ModelTag = "model";
    public const string TenantTag = "tenant";

    /// <summary><c>input</c> (not cached), <c>cached_input</c> or <c>output</c> (reasoning included).</summary>
    public const string TokenTypeTag = "token_type";

    /// <summary>Tenant tag value for calls made outside an <c>AiCallContext</c>.</summary>
    public const string NoTenant = "none";

    public AiTelemetry(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);

        var meter = meterFactory.Create(SourceName); // owned and disposed by the factory
        Tokens = meter.CreateCounter<long>(TokensInstrument, unit: "{token}", description: "Tokens used by model calls, by role, model, tenant and token type.");
        CostUsd = meter.CreateCounter<double>(CostInstrument, unit: "USD", description: "Estimated cost of model calls from the indicative Ai:Pricing table.");
    }

    public Counter<long> Tokens { get; }

    public Counter<double> CostUsd { get; }
}
