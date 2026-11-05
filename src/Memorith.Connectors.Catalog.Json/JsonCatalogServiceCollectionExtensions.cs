using Memorith.Core.Catalog;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Memorith.Connectors.Catalog.Json;

public static class JsonCatalogServiceCollectionExtensions
{
    /// <summary>
    /// Registers the JSON folder catalog source and the field mapper from the <c>Catalog</c> section:
    /// <c>Catalog:FieldMap</c>, <c>Catalog:Split</c>, <c>Catalog:Ignore</c> and <c>Catalog:Json</c>.
    /// Configuration errors (no <c>Path</c>, no <c>FieldMap:Id</c>) fail at resolve time.
    /// </summary>
    public static IServiceCollection AddJsonCatalogSource(this IServiceCollection services, IConfiguration catalogSection)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(catalogSection);

        var catalog = BindCatalogOptions(catalogSection);
        var json = catalogSection.GetSection("Json").Get<JsonCatalogSourceOptions>() ?? new JsonCatalogSourceOptions();

        services.AddSingleton(catalog);
        services.AddSingleton(json);
        services.AddSingleton<CatalogFieldMapper>();
        services.AddSingleton<ICatalogSource, JsonFileCatalogSource>();
        return services;
    }

    /// <summary>
    /// Binds <see cref="CatalogOptions"/>. A field map key set to JSON <c>null</c> (or an empty string) means
    /// "not mapped", even where the property has a default; a key left out keeps its default.
    /// </summary>
    public static CatalogOptions BindCatalogOptions(IConfiguration catalogSection)
    {
        ArgumentNullException.ThrowIfNull(catalogSection);

        var options = new CatalogOptions();
        catalogSection.Bind(options);
        return options;
    }
}
