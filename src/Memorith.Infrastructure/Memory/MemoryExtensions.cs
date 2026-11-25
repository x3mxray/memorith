using Memorith.Core.Memory;
using Memorith.Infrastructure.Verticals;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Memorith.Infrastructure.Memory;

public static class MemoryExtensions
{
    /// <summary>
    /// Registers the fact expiry job from the <c>Memory:Expiry</c> section. Needs persistence
    /// (<c>AddMemorithPersistence</c>) and messaging (it publishes <c>MemoryChanged</c> through the outbox). The hosted service runs only when <c>Memory:Expiry:Enabled</c> is true (the default).
    /// </summary>
    public static TBuilder AddMemorithFactExpiry<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddMemorithFactExpiry(builder.Configuration);
        return builder;
    }

    public static IServiceCollection AddMemorithFactExpiry(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var section = configuration.GetSection(FactExpiryOptions.SectionName);
        services.AddOptions<FactExpiryOptions>()
            .Bind(section)
            .Validate(o => o.Interval > TimeSpan.Zero && o.BatchSize > 0,
                "Memory:Expiry:Interval and Memory:Expiry:BatchSize must be positive.")
            .ValidateOnStart();

        services.TryAddSingleton(TimeProvider.System);
        services.AddMetrics();
        services.TryAddSingleton<MemoryTelemetry>();
        services.TryAddSingleton<FactExpiryService>();
        if ((section.Get<FactExpiryOptions>() ?? new FactExpiryOptions()).Enabled)
        {
            services.AddHostedService(sp => sp.GetRequiredService<FactExpiryService>());
        }

        return services;
    }

    /// <summary>
    /// Registers the fact writer (<see cref="IFactWriter"/>), <see cref="FactSearch"/> and <see cref="FactEmbedder"/>.
    /// Needs persistence, messaging (the outbox) and AI (<c>AddMemorithAi</c>, for the Embedding role).
    /// </summary>
    public static IServiceCollection AddMemorithFactStore(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(TimeProvider.System);
        services.AddMetrics();
        services.TryAddSingleton<MemoryTelemetry>();
        services.TryAddScoped<FactEmbedder>();
        services.AddMemorithVerticals();
        services.TryAddSingleton<FactWriteCycle>();
        services.TryAddScoped<FactSearch>();
        services.TryAddScoped<IFactWriter, FactWriter>();
        return services;
    }
}
