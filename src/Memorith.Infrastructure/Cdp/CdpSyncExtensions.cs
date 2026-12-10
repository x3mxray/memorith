using Memorith.Core.Behaviour;
using Memorith.Infrastructure.Ingestion;
using Memorith.Infrastructure.Verticals;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Wolverine;

namespace Memorith.Infrastructure.Cdp;

public static class CdpSyncExtensions
{
    /// <summary>Whether the CdpSync role is switched on (<c>Cdp:Sync:Enabled</c>).</summary>
    public static bool IsCdpSyncEnabled(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return configuration.GetValue<bool>($"{CdpSyncOptions.SectionName}:Sync:Enabled");
    }

    /// <summary>
    /// Registers the CdpSync role (architecture §6.2, ADR-0018) when <c>Cdp:Sync:Enabled</c> is true: the
    /// <see cref="MemoryChangedCdpSync"/> and <see cref="CdpSyncDueCdpSync"/> handlers, <see cref="CdpTraitSync"/> and the
    /// retry timer. The trait sinks (<c>ICdpTraitSink</c>) come from <c>AddSitecoreCdp</c>, which the host calls too
    /// (Infrastructure doesn't reference the connector). Only for <c>Memorith.Workers</c>; needs persistence and messaging.
    /// The section is validated at startup: unknown sinks, a role with no sink, bad retry settings.
    /// </summary>
    public static TBuilder AddMemorithCdpSync<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddMemorithCdpSync(builder.Configuration);
        return builder;
    }

    public static IServiceCollection AddMemorithCdpSync(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        if (!IsCdpSyncEnabled(configuration))
        {
            return services;
        }

        services.AddOptions<CdpSyncOptions>()
            .Bind(configuration.GetSection(CdpSyncOptions.SectionName))
            .Validate(o => o.Validate().Count == 0, "Cdp: invalid CDP sync settings (unknown sink, bad tenant key or retry settings).")
            .Validate(o => o.Sinks.Count > 0 || o.Tenants.Values.Any(t => t.Sinks.Count > 0), "Cdp:Sync:Enabled needs at least one sink in Cdp:Sinks (event or dataExtension).")
            .ValidateOnStart();

        // Read once from the section the Ingestion role owns, without binding its options again.
        var aggregates = configuration.GetSection("Ingestion:Aggregates").Get<AggregateOptions>() ?? new AggregateOptions();
        services.TryAddSingleton(new CdpTraitSettings(new Dictionary<AffinityDimension, TimeSpan>
        {
            [AffinityDimension.Brand] = aggregates.Brand.HalfLife,
            [AffinityDimension.Category] = aggregates.Category.HalfLife,
            [AffinityDimension.Product] = aggregates.Product.HalfLife,
            [AffinityDimension.PriceBand] = aggregates.PriceBand.HalfLife,
        }));

        services.AddMemorithVerticals();
        services.TryAddSingleton(TimeProvider.System);
        services.AddMetrics();
        services.TryAddSingleton<CdpSyncTelemetry>();
        services.TryAddScoped<CdpTraitSync>();
        // By type, not a factory: Wolverine generates handler code without service location.
        services.TryAddScoped<Erasure.IErasureCdpClearer, CdpTraitSync>();
        services.TryAddSingleton<CdpSyncRetryTimer>();
        services.AddHostedService(sp => sp.GetRequiredService<CdpSyncRetryTimer>());

        services.ConfigureWolverine(opts =>
        {
            opts.Discovery.IncludeType(typeof(MemoryChangedCdpSync));
            opts.Discovery.IncludeType(typeof(CdpSyncDueCdpSync));
        });

        return services;
    }
}
