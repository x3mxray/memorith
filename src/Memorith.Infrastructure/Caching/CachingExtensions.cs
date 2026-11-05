using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Caching.StackExchangeRedis;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Memorith.Infrastructure.Caching;

public static class CachingExtensions
{
    /// <summary>
    /// Registers <see cref="HybridCache"/> (in-memory L1) with the L2 chosen by <c>Cache:L2</c>:
    /// <c>postgres</c> (default; the UNLOGGED <c>cache_entry</c> table plus its cleanup service),
    /// <c>valkey</c> (connection string <c>valkey</c>) or <c>none</c> (L1 only). See ADR-0006.
    /// Keys must carry the tenant: build them with <see cref="CacheKeys"/>.
    /// </summary>
    public static TBuilder AddMemorithCaching<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddMemorithCaching(builder.Configuration);
        return builder;
    }

    /// <summary>Registers caching from the <c>Cache</c> section and connection strings of <paramref name="configuration"/>.</summary>
    public static IServiceCollection AddMemorithCaching(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var section = configuration.GetSection(CacheOptions.SectionName);
        var cacheOptions = section.Get<CacheOptions>() ?? new CacheOptions();
        services.AddOptions<CacheOptions>()
            .Bind(section)
            .Validate(o => o.DefaultExpiration > TimeSpan.Zero && o.LocalExpiration > TimeSpan.Zero,
                "Cache:DefaultExpiration and Cache:LocalExpiration must be positive.")
            .Validate(o => o.Postgres.CleanupInterval > TimeSpan.Zero && o.Postgres.CleanupBatchSize > 0,
                "Cache:Postgres:CleanupInterval and Cache:Postgres:CleanupBatchSize must be positive.")
            .ValidateOnStart();

        services.TryAddSingleton(TimeProvider.System);
        services.AddMetrics();
        services.TryAddSingleton<CacheTelemetry>();

        services.AddHybridCache();
        services.AddOptions<HybridCacheOptions>().Configure<IOptions<CacheOptions>>((hybrid, cache) =>
        {
            var o = cache.Value;
            hybrid.MaximumPayloadBytes = o.MaximumPayloadBytes;
            hybrid.DefaultEntryOptions = new HybridCacheEntryOptions
            {
                Expiration = o.DefaultExpiration,
                LocalCacheExpiration = o.LocalExpiration < o.DefaultExpiration ? o.LocalExpiration : o.DefaultExpiration,
            };
        });

        switch (cacheOptions.L2)
        {
            case CacheL2.Postgres:
                services.TryAddSingleton(sp =>
                {
                    var name = sp.GetRequiredService<IOptions<CacheOptions>>().Value.Postgres.ConnectionStringName;
                    var config = sp.GetRequiredService<IConfiguration>();
                    return new PostgresCacheDataSource(() => RequiredConnectionString(config, name));
                });
                services.Replace(ServiceDescriptor.Singleton<IDistributedCache, PostgresDistributedCache>());
                services.TryAddSingleton<PostgresCacheCleanupService>();
                if (cacheOptions.Postgres.CleanupEnabled)
                {
                    services.AddHostedService(sp => sp.GetRequiredService<PostgresCacheCleanupService>());
                }

                break;

            case CacheL2.Valkey:
                services.AddStackExchangeRedisCache(_ => { });
                services.AddOptions<RedisCacheOptions>().Configure<IConfiguration, IOptions<CacheOptions>>((redis, config, cache) =>
                {
                    var valkey = cache.Value.Valkey;
                    redis.Configuration = RequiredConnectionString(config, valkey.ConnectionStringName);
                    redis.InstanceName = valkey.InstanceName;
                });
                break;

            case CacheL2.None:
                // HybridCache runs on L1 alone when no IDistributedCache is registered.
                services.RemoveAll<IDistributedCache>();
                break;

            default:
                throw new InvalidOperationException($"Unknown Cache:L2 value '{cacheOptions.L2}'. Use postgres, valkey or none.");
        }

        return services;
    }

    private static string RequiredConnectionString(IConfiguration configuration, string name) =>
        configuration.GetConnectionString(name)
        ?? throw new InvalidOperationException(
            $"Connection string '{name}' is missing for the L2 cache. Run through the AppHost or set ConnectionStrings__{name} (or set Cache:L2 to none).");
}
