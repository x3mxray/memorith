using System.Threading.RateLimiting;
using Memorith.Core.Cdp;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;
using Polly;

namespace Memorith.Connectors.Sitecore;

public static class CdpServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="ICdpClient"/> from the <c>Cdp</c> section, and the trait sinks (<see cref="CdpEventTraitSink"/>,
    /// <see cref="CdpDataExtensionTraitSink"/>) as <see cref="ICdpTraitSink"/>. Missing credentials fail on the first call, not at
    /// startup, so a process that never calls CDP starts without them. Both HTTP clients replace the standard resilience
    /// handler (which ServiceDefaults adds to every client) with their own pipeline, outermost first:
    /// a token-bucket rate limiter (<c>Cdp:RequestsPerSecond</c>; excess requests wait), retries on 429, 408, 5xx,
    /// timeouts and network errors with exponential backoff and jitter or the response's <c>Retry-After</c>
    /// (<c>Cdp:Retry</c>), and a per-attempt timeout (<c>Cdp:Timeout</c>).
    /// </summary>
    public static IServiceCollection AddSitecoreCdp(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<CdpOptions>().Bind(configuration.GetSection(CdpOptions.SectionName));
        services.TryAddSingleton(TimeProvider.System);
        AddClient(services, CdpClient.RestClientName);
        AddClient(services, CdpClient.EventsClientName);
        services.TryAddSingleton<ICdpClient, CdpClient>();

        // The trait sinks the CDP Sync Worker picks by name from Cdp:Sinks (ADR-0018).
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ICdpTraitSink, CdpEventTraitSink>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ICdpTraitSink, CdpDataExtensionTraitSink>());
        return services;
    }

    private static void AddClient(IServiceCollection services, string name)
    {
#pragma warning disable EXTEXP0001 // RemoveAllResilienceHandlers is marked experimental; it is the documented way to opt one client out.
        services.AddHttpClient(name)
            .RemoveAllResilienceHandlers()
            .AddResilienceHandler(name, (pipeline, context) =>
            {
                var options = context.ServiceProvider.GetRequiredService<IOptions<CdpOptions>>().Value;
                var retry = options.Retry;
                var perSecond = Math.Max(1, options.RequestsPerSecond);
                pipeline.AddRateLimiter(new TokenBucketRateLimiter(new TokenBucketRateLimiterOptions
                {
                    TokenLimit = perSecond,
                    TokensPerPeriod = perSecond,
                    ReplenishmentPeriod = TimeSpan.FromSeconds(1),
                    QueueLimit = 10_000,
                    QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                    AutoReplenishment = true,
                }));

                if (retry.MaxAttempts > 1)
                {
                    pipeline.AddRetry(new HttpRetryStrategyOptions
                    {
                        MaxRetryAttempts = retry.MaxAttempts - 1,
                        BackoffType = DelayBackoffType.Exponential,
                        UseJitter = true,
                        Delay = retry.BaseDelay,
                        MaxDelay = retry.MaxDelay,
                        ShouldRetryAfterHeader = true,
                        OnRetry = args =>
                        {
                            CdpTelemetry.Retries.Add(1, new KeyValuePair<string, object?>("client", name));
                            return ValueTask.CompletedTask;
                        },
                    });
                }

                pipeline.AddTimeout(options.Timeout);
            });
#pragma warning restore EXTEXP0001
    }
}
