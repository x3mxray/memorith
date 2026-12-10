using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Wolverine;

namespace Memorith.Infrastructure.Erasure;

public static class ErasureExtensions
{
    /// <summary>
    /// Registers <see cref="GuestErasureRequests"/>, which starts a GDPR erasure (T5.1), for the Memory API and Memorith Admin.
    /// Needs persistence and messaging (the outbox).
    /// </summary>
    public static IServiceCollection AddMemorithErasureRequests(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        AddCommon(services, configuration);
        services.TryAddScoped<GuestErasureRequests>();
        return services;
    }

    /// <summary>
    /// Registers the Workers' half of GDPR erasure (T5.1): the <see cref="GuestErasedErasure"/> handler, <see cref="GuestEraser"/>
    /// and the erasure timer. Not a switchable role: every Workers process can erase. CDP is cleared when the CdpSync role is
    /// on in the same process (<c>AddMemorithCdpSync</c> registers <see cref="IErasureCdpClearer"/>). Needs persistence and
    /// messaging.
    /// </summary>
    public static TBuilder AddMemorithErasure<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddMemorithErasure(builder.Configuration);
        return builder;
    }

    public static IServiceCollection AddMemorithErasure(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        AddCommon(services, configuration);
        services.TryAddScoped<GuestEraser>();
        services.TryAddSingleton<ErasureTimer>();
        services.AddHostedService(sp => sp.GetRequiredService<ErasureTimer>());
        services.ConfigureWolverine(opts => opts.Discovery.IncludeType(typeof(GuestErasedErasure)));
        return services;
    }

    private static void AddCommon(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<ErasureOptions>()
            .Bind(configuration.GetSection(ErasureOptions.SectionName))
            .Validate(o => o.Validate().Count == 0, "Erasure: invalid settings (RedeliverAfter, timer or Cdp retry settings).")
            .ValidateOnStart();
        services.TryAddSingleton(TimeProvider.System);
        services.AddMetrics();
        services.TryAddSingleton<ErasureTelemetry>();
    }
}
