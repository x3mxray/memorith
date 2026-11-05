using Memorith.Core.Ai;
using Memorith.Infrastructure.Ai;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

public static class AiServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="IAiRoleResolver"/> and its pipeline from the <c>Ai</c> section of
    /// <paramref name="configuration"/> (the root configuration). Register a different
    /// <see cref="IAiBudgetStore"/>, <see cref="IAiClientFactory"/> or <see cref="TimeProvider"/> before
    /// calling this to replace the defaults.
    /// </summary>
    public static IServiceCollection AddMemorithAi(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<AiOptions>()
            .Bind(configuration.GetSection(AiOptions.SectionName))
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<AiOptions>, AiOptionsValidator>());

        services.AddMetrics();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IAiBudgetStore, InMemoryAiBudgetStore>();
        services.TryAddSingleton<IAiClientFactory, OpenAIClientFactory>();
        services.TryAddSingleton<AiTelemetry>();
        services.TryAddSingleton<AiCostCalculator>();
        services.TryAddSingleton<AiUsageTracker>();
        services.TryAddSingleton<IAiRoleResolver, AiRoleResolver>();

        return services;
    }
}
