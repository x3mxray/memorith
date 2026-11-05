using Memorith.Core.Ai;
using Memorith.Infrastructure.Ingestion;
using Memorith.Infrastructure.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.ErrorHandling;

namespace Memorith.Infrastructure.Extraction;

public static class ExtractionExtensions
{
    /// <summary>
    /// Registers the Extraction Worker role from the <c>Extraction</c> and <c>Ai</c> sections: the
    /// <see cref="ExtractionBatchReadyExtraction"/> handler, the AI roles (<c>Extraction</c>, <c>Consolidation</c>,
    /// <c>Embedding</c>), the fact store and the budget retry policy. Nothing is registered when
    /// <c>Extraction:Enabled</c> is false. Only for processes with <c>MessagingRole.Processor</c>
    /// (<c>Memorith.Workers</c>); needs persistence and messaging.
    /// </summary>
    public static TBuilder AddMemorithExtraction<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddMemorithExtraction(builder.Configuration);
        return builder;
    }

    public static IServiceCollection AddMemorithExtraction(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var section = configuration.GetSection(ExtractionOptions.SectionName);
        var options = section.Get<ExtractionOptions>() ?? new ExtractionOptions();
        if (!options.Enabled)
        {
            return services;
        }

        services.AddOptions<ExtractionOptions>()
            .Bind(section)
            .Validate(Validate, "Extraction: MinConfidence, DuplicateSimilarity and AmbiguousSimilarity must be within 0..1 with " +
                "AmbiguousSimilarity <= DuplicateSimilarity; MaxCandidatesPerBatch, MaxTextChars and SimilarFacts at least 1; " +
                "MaxContextFacts not negative; BudgetRetryDelay positive.")
            .ValidateOnStart();

        services.AddMemorithAi(configuration);
        services.AddMemorithFactStore();
        services.TryAddSingleton(TimeProvider.System);
        services.AddMetrics();
        services.TryAddSingleton<ExtractionTelemetry>();
        services.TryAddSingleton<FactExtractor>();
        services.TryAddSingleton<FactConsolidator>();
        services.TryAddSingleton<IExtractionClassifier, NoOpExtractionClassifier>();
        services.TryAddScoped<ExtractionProcessor>();

        var budgetRetryDelay = options.BudgetRetryDelay > TimeSpan.Zero ? options.BudgetRetryDelay : TimeSpan.FromMinutes(15);
        services.ConfigureWolverine(opts =>
        {
            opts.Discovery.IncludeType(typeof(ExtractionBatchReadyExtraction));

            // Budget used up: the transaction rolled back and nothing was written, so the batch is simply tried
            // again later, as often as needed (the daily budget resets at midnight UTC). Never dead-lettered.
            opts.Policies.OnException<BudgetExceededException>().ScheduleRetryIndefinitely(budgetRetryDelay);
        });

        return services;
    }

    internal static bool Validate(ExtractionOptions o) =>
        o.MinConfidence is >= 0 and <= 1
        && o.DuplicateSimilarity is > 0 and <= 1
        && o.AmbiguousSimilarity is > 0 and <= 1
        && o.AmbiguousSimilarity <= o.DuplicateSimilarity
        && o.MaxCandidatesPerBatch >= 1
        && o.MaxTextChars >= 1
        && o.SimilarFacts >= 1
        && o.MaxContextFacts >= 0
        && o.BudgetRetryDelay > TimeSpan.Zero;
}
