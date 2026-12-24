using Memorith.Infrastructure.Cdp;
using Memorith.Infrastructure.Verticals;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Wolverine;

namespace Memorith.Infrastructure.Insights;

public static class InsightsExtensions
{
    /// <summary>
    /// Registers the Insights recorder (T4d.9) when <c>Insights:Record:Enabled</c> is true (the default): the
    /// <see cref="MemoryChangedInsights"/> handler and <see cref="TraitMembershipRecorder"/>, which keep
    /// <c>trait_membership</c> in step with each guest's projected traits. Only for <c>Memorith.Workers</c>; needs
    /// persistence and messaging.
    /// </summary>
    public static TBuilder AddMemorithInsightsRecorder<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddMemorithInsightsRecorder(builder.Configuration);
        return builder;
    }

    public static IServiceCollection AddMemorithInsightsRecorder(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        if (!configuration.GetValue($"{InsightsOptions.SectionName}:Record:Enabled", defaultValue: true))
        {
            return services;
        }

        services.AddMemorithInsightsCore(configuration);
        services.TryAddScoped<TraitMembershipRecorder>();
        services.ConfigureWolverine(opts => opts.Discovery.IncludeType(typeof(MemoryChangedInsights)));
        return services;
    }

    /// <summary>
    /// Registers <see cref="TraitMembershipBackfill"/> and the recorder it calls, without the handler: for the
    /// <c>backfill-insights</c> command, which runs without messaging.
    /// </summary>
    public static IServiceCollection AddMemorithInsightsBackfill(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddMemorithInsightsCore(configuration);
        services.TryAddScoped<TraitMembershipRecorder>();
        services.TryAddSingleton<TraitMembershipBackfill>();
        return services;
    }

    /// <summary>
    /// Registers <see cref="SegmentInsightsReader"/> for the Insights API (<c>Memorith.Api</c>). Validates the
    /// <c>Insights</c> section at startup.
    /// </summary>
    public static IServiceCollection AddMemorithInsightsReader(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddMemorithInsightsCore(configuration);
        services.TryAddScoped<SegmentInsightsReader>();
        return services;
    }

    private static void AddMemorithInsightsCore(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<InsightsOptions>()
            .Bind(configuration.GetSection(InsightsOptions.SectionName))
            .Validate(o => o.Validate().Count == 0, "Insights: invalid settings (MinGroupSize below the floor, a tenant key that is not a GUID, or a bad MaxLookback).")
            .ValidateOnStart();
        services.AddMemorithVerticals();
        services.TryAddSingleton(CdpTraitSettings.From(configuration));
        services.TryAddScoped<GuestTraitProjection>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddMetrics();
        services.TryAddSingleton<InsightsTelemetry>();
    }
}
