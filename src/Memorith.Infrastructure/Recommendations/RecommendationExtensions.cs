using Memorith.Core.Catalog;
using Memorith.Core.Recommendations;
using Memorith.Core.Verticals;
using Memorith.Infrastructure.Verticals;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Wolverine;

namespace Memorith.Infrastructure.Recommendations;

public static class RecommendationExtensions
{
    /// <summary>
    /// Registers recommendation serving, shared by the API (read path) and the Workers (warm-up):
    /// the engine (<see cref="IRecommendationEngine"/>, singleton) with its database-backed candidate providers
    /// (vector, co-purchase, category, popular), the <c>Recommendations</c> options (engine weights per tenant and
    /// slot, <see cref="IRecommendationSettingsProvider"/>), the <c>Recommendation:Session</c> options, the session
    /// cache (<see cref="RecommendationSessionCache"/>), the product loader, the popular lists and the read path
    /// (<see cref="RecommendationReader"/>). Needs persistence and caching. No LLM: an
    /// <see cref="IRecommendationReranker"/> is used only if one is registered (T3.6), and never on the read path.
    /// </summary>
    public static TBuilder AddMemorithRecommendations<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddMemorithRecommendations(builder.Configuration);
        return builder;
    }

    public static IServiceCollection AddMemorithRecommendations(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<RecommendationOptions>()
            .Bind(configuration.GetSection(RecommendationOptions.SectionName))
            .Validate(ResolvesEverySlot, "Recommendations: a weight, candidate limit, MaxLimit, RecencyHalfLife, Rerank:TopN or boost rule is out of range.")
            .ValidateOnStart();

        services.AddOptions<RecommendationSessionOptions>()
            .Bind(configuration.GetSection(RecommendationSessionOptions.SectionName))
            .Validate(
                o => o.IsValid(out _),
                $"{RecommendationSessionOptions.SectionName}: Ttl must be positive and at most 24 h, RefreshAfter positive and shorter than Ttl, " +
                "MaxAge, PopularTtl and InlineTimeout positive, CachedItems at least 1, ContextNeighbours, MaxOrderAnchors, MaxCategoryScopes and " +
                $"ContextWeight not negative, and every slot name {RecommendationSlots.Rule}.")
            .ValidateOnStart();

        // Catalog:FilterableAttributes (and every item kind's, T3c.4) is owned by the catalog; read it once into a fresh
        // instance rather than binding the registered CatalogOptions again (a second Bind would append to its lists).
        var catalog = new CatalogOptions();
        catalog.FilterableAttributes.AddRange(
            (configuration.GetSection(CatalogOptions.SectionName).Get<CatalogOptions>() ?? new CatalogOptions()).AllFilterableAttributes);
        services.AddMemorithVerticals();
        services.TryAddSingleton<IRecommendationSettingsProvider>(sp =>
        {
            var monitor = sp.GetRequiredService<IOptionsMonitor<RecommendationOptions>>();
            return new OptionsRecommendationSettingsProvider(() => monitor.CurrentValue, () => catalog, sp.GetRequiredService<IVerticalPackProvider>());
        });

        services.TryAddSingleton(TimeProvider.System);
        services.AddMetrics();
        services.TryAddSingleton<RecommendationServingTelemetry>();

        services.TryAddScoped<IProductSnapshotLoader, ProductSnapshotLoader>();
        services.TryAddScoped<RelatedItemsQuery>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ICandidateProvider, VectorCandidateProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ICandidateProvider, RelatedCandidateProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ICandidateProvider, CoPurchaseCandidateProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ICandidateProvider, CategoryCandidateProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ICandidateProvider, PopularCandidateProvider>());
        services.TryAddSingleton<IRecommendationEngine>(sp => new RecommendationEngine(
            sp.GetServices<ICandidateProvider>(),
            sp.GetRequiredService<IRecommendationSettingsProvider>(),
            sp.GetService<IRecommendationReranker>(),
            sp.GetRequiredService<TimeProvider>()));

        services.TryAddSingleton<RecommendationSessionCache>();
        services.TryAddScoped<PopularLists>();
        services.TryAddScoped<RecommendationReader>();
        return services;
    }

    /// <summary>
    /// Registers the Recommendation role's session warm-up (<see cref="SessionStartedWarmUp"/>) when
    /// <c>Recommendation:WarmUp:Enabled</c> (default true), plus <see cref="AddMemorithRecommendations(IServiceCollection, IConfiguration)"/>.
    /// Only for processes with <c>MessagingRole.Processor</c> (<c>Memorith.Workers</c>).
    /// </summary>
    public static TBuilder AddMemorithSessionWarmUp<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddMemorithRecommendations(builder.Configuration);
        var warmUp = builder.Configuration.GetSection(RecommendationWarmUpOptions.SectionName).Get<RecommendationWarmUpOptions>() ?? new RecommendationWarmUpOptions();
        if (!warmUp.Enabled)
        {
            return builder;
        }

        builder.Services.TryAddSingleton<SessionWarmUp>();
        builder.Services.ConfigureWolverine(opts => opts.Discovery.IncludeType(typeof(SessionStartedWarmUp)));
        return builder;
    }

    private static bool ResolvesEverySlot(RecommendationOptions options)
    {
        try
        {
            options.Resolve(Guid.Empty, "default");
            foreach (var slot in options.Slots.Keys)
            {
                options.Resolve(Guid.Empty, slot);
            }

            foreach (var (tenant, tenantOptions) in options.Tenants)
            {
                if (Guid.TryParse(tenant, out var tenantId))
                {
                    foreach (var slot in tenantOptions.Slots.Keys.Append("default"))
                    {
                        options.Resolve(tenantId, slot);
                    }
                }
            }

            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
