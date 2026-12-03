using Memorith.Connectors.Catalog.Json;
using Memorith.Connectors.Sitecore.ExperienceEdge;
using Memorith.Core.Catalog;
using Memorith.Infrastructure.Catalog;

namespace Memorith.Workers;

/// <summary>
/// The CatalogSync worker role: the scheduled sync (<c>Catalog:Sync:Enabled</c>) and the on-demand
/// <c>sync-catalog</c> command share this registration.
/// </summary>
internal static class CatalogSyncRole
{
    public static bool IsEnabled(IConfiguration configuration) =>
        configuration.GetValue<bool>($"{CatalogSyncOptions.SectionName}:{nameof(CatalogSyncOptions.Enabled)}");

    /// <summary>Registers the configured catalog source, the AI role resolver and the sync.</summary>
    public static void Add(HostApplicationBuilder builder, bool scheduled)
    {
        var catalog = builder.Configuration.GetSection(CatalogOptions.SectionName);
        var source = catalog[nameof(CatalogOptions.Source)] ?? JsonFileCatalogSource.SourceName;
        if (string.Equals(source, JsonFileCatalogSource.SourceName, StringComparison.OrdinalIgnoreCase))
        {
            builder.Services.AddJsonCatalogSource(catalog);
        }
        else if (string.Equals(source, ExperienceEdgeCatalogSource.SourceName, StringComparison.OrdinalIgnoreCase))
        {
            builder.Services.AddExperienceEdgeCatalogSource(catalog);
        }
        else
        {
            throw new NotSupportedException(
                $"Catalog:Source '{source}' is not supported; use '{JsonFileCatalogSource.SourceName}' or '{ExperienceEdgeCatalogSource.SourceName}'.");
        }

        builder.Services.AddMemorithAi(builder.Configuration);
        builder.Services.AddMemorithCatalogSync(builder.Configuration, scheduled);
    }
}
