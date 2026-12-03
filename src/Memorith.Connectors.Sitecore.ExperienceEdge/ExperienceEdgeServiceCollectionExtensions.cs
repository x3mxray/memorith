using Memorith.Core.Catalog;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Memorith.Connectors.Sitecore.ExperienceEdge;

public static class ExperienceEdgeServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Experience Edge catalog source and the field mapper from the <c>Catalog</c> section
    /// (<c>Catalog:Edge</c> plus the usual field map, kinds, split, ignore and embedding settings). Configuration
    /// errors fail when the source is resolved. The source's HTTP client has no standard resilience handler: the
    /// source backs off on 429 itself (<c>Catalog:Edge:Retry</c>), so the two would multiply the retries.
    /// </summary>
    public static IServiceCollection AddExperienceEdgeCatalogSource(this IServiceCollection services, IConfiguration catalogSection)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(catalogSection);

        var catalog = new CatalogOptions();
        catalogSection.Bind(catalog);
        var edge = catalogSection.GetSection("Edge").Get<ExperienceEdgeOptions>() ?? new ExperienceEdgeOptions();

        services.AddSingleton(catalog);
        services.AddSingleton(edge);
        services.AddSingleton<CatalogFieldMapper>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddLogging();
#pragma warning disable EXTEXP0001 // RemoveAllResilienceHandlers is marked experimental; it is the documented way to opt one client out.
        services.AddHttpClient(ExperienceEdgeClient.HttpClientName).RemoveAllResilienceHandlers();
#pragma warning restore EXTEXP0001
        services.AddSingleton<ICatalogSource, ExperienceEdgeCatalogSource>();
        return services;
    }
}
