using Memorith.Infrastructure.Memory;
using Memorith.Infrastructure.Verticals;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Wolverine;

namespace Memorith.Infrastructure.Ingestion;

public static class IngestionExtensions
{
    /// <summary>
    /// Registers the Ingestion Worker role from the <c>Ingestion</c> and <c>Extraction</c> sections: its Wolverine
    /// handlers (<see cref="SignalReceivedIngestion"/>, <see cref="IdentityLinkedIngestion"/>,
    /// <see cref="ExtractionBatchDueIngestion"/>) and the batch timer. Nothing is registered when
    /// <c>Ingestion:Enabled</c> is false. Only for processes with <c>MessagingRole.Processor</c>
    /// (<c>Memorith.Workers</c>); needs persistence and messaging.
    /// </summary>
    public static TBuilder AddMemorithIngestion<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddMemorithIngestion(builder.Configuration);
        return builder;
    }

    public static IServiceCollection AddMemorithIngestion(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var section = configuration.GetSection(IngestionOptions.SectionName);
        if (!(section.Get<IngestionOptions>() ?? new IngestionOptions()).Enabled)
        {
            return services;
        }

        services.AddOptions<IngestionOptions>()
            .Bind(section)
            .Validate(Validate, "Ingestion: SessionInactivityGap, Batch:MaxAge, Batch:TimerInterval and Batch:TimerRetryDelay must be positive; " +
                "Batch:MaxSignals and Batch:TimerBatchSize at least 1; every half-life positive; price bands positive and ascending.")
            .ValidateOnStart();
        services.AddOptions<ExtractionOptions>().Bind(configuration.GetSection(ExtractionOptions.SectionName));

        services.TryAddSingleton(TimeProvider.System);
        services.AddMetrics();
        services.TryAddSingleton<IngestionTelemetry>();

        // A merge carries facts over through the write cycle (rules only, no model call).
        services.AddMemorithVerticals();
        services.TryAddSingleton<MemoryTelemetry>();
        services.TryAddSingleton<FactWriteCycle>();
        services.TryAddSingleton<IngestionProcessor>();
        services.TryAddSingleton<ExtractionBatchTimer>();
        services.AddHostedService(sp => sp.GetRequiredService<ExtractionBatchTimer>());

        services.ConfigureWolverine(opts =>
        {
            opts.Discovery.IncludeType(typeof(SignalReceivedIngestion));
            opts.Discovery.IncludeType(typeof(IdentityLinkedIngestion));
            opts.Discovery.IncludeType(typeof(ExtractionBatchDueIngestion));
        });

        return services;
    }

    internal static bool Validate(IngestionOptions o)
    {
        var bands = o.Aggregates.EffectivePriceBands;
        var ascending = bands.Count == 0 || (bands[0] > 0 && bands.Zip(bands.Skip(1)).All(p => p.Second > p.First));
        return o.SessionInactivityGap > TimeSpan.Zero
            && o.Batch.MaxSignals >= 1
            && o.Batch.MaxAge > TimeSpan.Zero
            && o.Batch.TimerInterval > TimeSpan.Zero
            && o.Batch.TimerRetryDelay > TimeSpan.Zero
            && o.Batch.TimerBatchSize >= 1
            && new[] { o.Aggregates.Brand, o.Aggregates.Category, o.Aggregates.Product, o.Aggregates.PriceBand }.All(d => d.HalfLife > TimeSpan.Zero)
            && ascending;
    }
}
