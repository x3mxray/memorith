using Memorith.Core.Catalog;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Memorith.Infrastructure.Catalog;

public static class CatalogExtensions
{
    /// <summary>
    /// Registers <see cref="CatalogSync"/> from the <c>Catalog</c> section (<c>Catalog:Sync</c>,
    /// <c>Catalog:Embedding</c>). Needs persistence, messaging (the outbox), the AI role resolver, and a catalog
    /// source with its <see cref="CatalogOptions"/> and <see cref="CatalogFieldMapper"/> (e.g. <c>AddJsonCatalogSource</c>).
    /// </summary>
    /// <param name="services">The services.</param>
    /// <param name="configuration">The root configuration.</param>
    /// <param name="scheduled">
    /// Whether to run the scheduled sync as a hosted service when <c>Catalog:Sync:Enabled</c> is true. False for
    /// one-shot use (the <c>sync-catalog</c> command).
    /// </param>
    public static IServiceCollection AddMemorithCatalogSync(this IServiceCollection services, IConfiguration configuration, bool scheduled = true)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var section = configuration.GetSection(CatalogSyncOptions.SectionName);
        var sync = services.AddOptions<CatalogSyncOptions>()
            .Bind(section)
            .Validate(o => o.Interval > TimeSpan.Zero && o.BatchSize > 0 && o.EmbeddingBatchSize > 0,
                "Catalog:Sync:Interval, Catalog:Sync:BatchSize and Catalog:Sync:EmbeddingBatchSize must be positive.");

        services.TryAddSingleton(TimeProvider.System);
        services.AddMetrics();
        services.TryAddSingleton<CatalogTelemetry>();
        services.TryAddSingleton(sp => new ProductEmbeddingText(sp.GetRequiredService<CatalogOptions>()));
        services.TryAddSingleton<CatalogSync>();

        if (scheduled && (section.Get<CatalogSyncOptions>() ?? new CatalogSyncOptions()).Enabled)
        {
            sync.Validate(o => !string.IsNullOrWhiteSpace(o.Tenant), "Catalog:Sync:Tenant (a tenant name) is required when Catalog:Sync:Enabled is true.")
                .ValidateOnStart();
            services.AddHostedService<CatalogSyncService>();
        }

        return services;
    }
}
