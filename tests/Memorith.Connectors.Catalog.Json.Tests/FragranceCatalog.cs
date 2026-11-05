using System.Text;
using System.Text.Json;
using Memorith.Core.Catalog;
using Microsoft.Extensions.Configuration;

namespace Memorith.Connectors.Catalog.Json.Tests;

/// <summary>The <c>Catalog</c> section documented in the architecture document §7 for the first client feed.</summary>
internal static class FragranceCatalog
{
    public static string SampleFolder => Path.Combine(AppContext.BaseDirectory, "samples", "catalog");

    public static IConfiguration Section(string path, string pattern)
    {
        var json = $$"""
            {
              "Catalog": {
                "Source": "json",
                "Json": { "Path": {{JsonSerializer.Serialize(path)}}, "Pattern": {{JsonSerializer.Serialize(pattern)}} },
                "FieldMap": {
                  "Id": "sku", "Name": "name", "Description": "description", "Brand": "brand",
                  "Categories": "categories", "Price": "price", "SalePrice": "salePrice", "Currency": "currency",
                  "Url": "url", "Image": "image", "IsActive": "isActive", "InStock": null
                },
                "Split": { "Separator": ",", "Fields": [ "categories", "olfactoryFamily", "topNote", "middleNote", "baseNote" ] },
                "Ignore": [ "taxonomies", "searchKeywords", "language", "country" ]
              }
            }
            """;

        return new ConfigurationBuilder()
            .AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json)))
            .Build()
            .GetSection(CatalogOptions.SectionName);
    }

    public static async Task<List<CatalogMapResult>> MapAllAsync(IConfiguration section)
    {
        var mapper = new CatalogFieldMapper(JsonCatalogServiceCollectionExtensions.BindCatalogOptions(section));
        var source = new JsonFileCatalogSource(section.GetSection("Json").Get<JsonCatalogSourceOptions>()!);

        var results = new List<CatalogMapResult>();
        await foreach (var result in mapper.MapAsync(source, TestContext.Current.CancellationToken))
        {
            results.Add(result);
        }

        return results;
    }
}
