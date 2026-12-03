using Memorith.Core.Behaviour;
using Memorith.Core.Catalog;
using Memorith.Core.Recommendations;
using Memorith.Infrastructure.Ingestion;
using Memorith.Infrastructure.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Wolverine;

namespace Memorith.Infrastructure.Profiles;

public static class GuestProfileExtensions
{
    /// <summary>
    /// Registers the Recommendation role's profile update from the <c>Recommendation:Profile</c> section: the
    /// <see cref="MemoryChangedProfileUpdate"/> and <see cref="GuestProfileRefreshDueProfileUpdate"/> handlers,
    /// <see cref="GuestProfileBuilder"/>, the <c>Embedding</c> AI role and the profile embedding timer (deferred
    /// embeddings). Nothing is registered when <c>Recommendation:Profile:Enabled</c> is false. Only for processes with
    /// <c>MessagingRole.Processor</c> (<c>Memorith.Workers</c>); needs persistence and messaging. The read side
    /// (<see cref="IGuestProfileStore"/>) comes with persistence.
    /// </summary>
    public static TBuilder AddMemorithGuestProfiles<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddMemorithGuestProfiles(builder.Configuration);
        return builder;
    }

    public static IServiceCollection AddMemorithGuestProfiles(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var section = configuration.GetSection(GuestProfileOptions.SectionName);
        if (!(section.Get<GuestProfileOptions>() ?? new GuestProfileOptions()).Enabled)
        {
            return services;
        }

        services.AddOptions<GuestProfileOptions>()
            .Bind(section)
            .Validate(
                o => o.MaxFacts >= 0 && o.MaxAffinities >= 0 && o.TopKeysPerDimension >= 0 && o.MaxTextChars >= 1
                    && o.AlreadyBoughtLookback > TimeSpan.Zero && o.MaxAlreadyBought >= 0
                    && o.EmbeddingRetryDelay > TimeSpan.Zero && o.TimerInterval > TimeSpan.Zero && o.TimerBatchSize >= 1,
                "Recommendation:Profile: MaxFacts, MaxAffinities, TopKeysPerDimension and MaxAlreadyBought must not be negative; MaxTextChars and " +
                "TimerBatchSize at least 1; AlreadyBoughtLookback, EmbeddingRetryDelay and TimerInterval positive.")
            .ValidateOnStart();

        // Read once from the sections the other roles own, without binding their options again (a second Bind would
        // append to list-valued settings such as Ingestion:Aggregates:PriceBands).
        var aggregates = configuration.GetSection("Ingestion:Aggregates").Get<AggregateOptions>() ?? new AggregateOptions();
        var filterable = (configuration.GetSection(CatalogOptions.SectionName).Get<CatalogOptions>() ?? new CatalogOptions()).AllFilterableAttributes;
        services.TryAddSingleton(sp => CompositionSettings(sp.GetRequiredService<IOptions<GuestProfileOptions>>().Value, aggregates, filterable));

        services.AddMemorithAi(configuration);
        services.AddMemorithFactStore();
        services.TryAddSingleton(TimeProvider.System);
        services.AddMetrics();
        services.TryAddSingleton<GuestProfileTelemetry>();
        services.TryAddScoped<GuestProfileBuilder>();
        services.TryAddSingleton<GuestProfileEmbeddingTimer>();
        services.AddHostedService(sp => sp.GetRequiredService<GuestProfileEmbeddingTimer>());

        services.ConfigureWolverine(opts =>
        {
            opts.Discovery.IncludeType(typeof(MemoryChangedProfileUpdate));
            opts.Discovery.IncludeType(typeof(GuestProfileRefreshDueProfileUpdate));
        });

        return services;
    }

    internal static ProfileCompositionSettings CompositionSettings(GuestProfileOptions options, AggregateOptions aggregates, IReadOnlyList<string> filterable) => new()
    {
        FilterableAttributes = [.. filterable.Where(a => !string.IsNullOrWhiteSpace(a))],
        SubjectFields = new Dictionary<string, string>(options.SubjectFields, StringComparer.OrdinalIgnoreCase),
        SizeCategories = new Dictionary<string, string>(options.SizeCategories, StringComparer.OrdinalIgnoreCase),
        MaxFacts = options.MaxFacts,
        MaxAffinities = options.MaxAffinities,
        TopKeysPerDimension = options.TopKeysPerDimension,
        MaxTextChars = options.MaxTextChars,
        Dimensions = new Dictionary<AffinityDimension, DimensionScale>
        {
            [AffinityDimension.Brand] = Scale(aggregates.Brand),
            [AffinityDimension.Category] = Scale(aggregates.Category),
            [AffinityDimension.PriceBand] = Scale(aggregates.PriceBand),
        },
    };

    private static DimensionScale Scale(DimensionOptions dimension) => new(dimension.HalfLife, dimension.Threshold);
}
