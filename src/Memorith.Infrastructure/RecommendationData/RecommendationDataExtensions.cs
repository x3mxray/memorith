using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Memorith.Infrastructure.RecommendationData;

public static class RecommendationDataExtensions
{
    /// <summary>
    /// Registers <see cref="RecommendationDataJobs"/> (co-purchase and popular items) from the
    /// <c>Recommendation:Jobs</c> section. Needs persistence. The read-side stores
    /// (<c>ICoPurchaseStore</c>, <c>IPopularItemsStore</c>) come with persistence and need nothing from here.
    /// </summary>
    /// <param name="services">The services.</param>
    /// <param name="configuration">The root configuration.</param>
    /// <param name="scheduled">
    /// Whether to run the jobs on a schedule as a hosted service when <c>Recommendation:Jobs:Enabled</c> is true.
    /// False for one-shot use (the <c>compute-reco-data</c> command).
    /// </param>
    public static IServiceCollection AddMemorithRecommendationData(this IServiceCollection services, IConfiguration configuration, bool scheduled = true)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var section = configuration.GetSection(RecommendationJobsOptions.SectionName);
        services.AddOptions<RecommendationJobsOptions>()
            .Bind(section)
            .Validate(
                o => o.Interval > TimeSpan.Zero
                    && o.CoPurchase.Lookback > TimeSpan.Zero && o.CoPurchase.MinSupport > 0 && o.CoPurchase.MaxNeighbours > 0 && o.CoPurchase.MaxBasketSize > 1
                    && o.Popular.Lookback > TimeSpan.Zero && o.Popular.HalfLife > TimeSpan.Zero && o.Popular.MaxItems > 0
                    && o.Popular.OrderWeight >= 0 && o.Popular.AddWeight >= 0 && o.Popular.ViewWeight >= 0,
                "Recommendation:Jobs: Interval, lookbacks, HalfLife, MinSupport, MaxNeighbours and MaxItems must be positive, MaxBasketSize at least 2, and weights not negative.")
            .ValidateOnStart();

        services.TryAddSingleton(TimeProvider.System);
        services.AddMetrics();
        services.TryAddSingleton<RecommendationDataTelemetry>();
        services.TryAddSingleton<RecommendationDataJobs>();

        if (scheduled && (section.Get<RecommendationJobsOptions>() ?? new RecommendationJobsOptions()).Enabled)
        {
            services.AddHostedService<RecommendationDataService>();
        }

        return services;
    }
}
