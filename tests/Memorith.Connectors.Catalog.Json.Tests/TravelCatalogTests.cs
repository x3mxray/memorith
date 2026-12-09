using System.Text.Json;
using Memorith.Core.Catalog;
using Microsoft.Extensions.Configuration;
using Shouldly;

namespace Memorith.Connectors.Catalog.Json.Tests;

/// <summary>
/// The synthetic travel fixture (<c>samples/catalog/travel/</c>) maps with the travel tenant's configuration
/// (<c>samples/verticals/travel/appsettings.travel.json</c>) and nothing else (T3c.4, T4d.4).
/// </summary>
public class TravelCatalogTests
{
    private static string Folder => Path.Combine(AppContext.BaseDirectory, "samples", "catalog", "travel");

    /// <summary>The tenant file's <c>Catalog</c> section, with <c>Json:Path</c> pointed at the copy next to the test assembly.</summary>
    internal static IConfigurationSection Section() =>
        new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "samples", "verticals", "travel", "appsettings.travel.json"))
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Catalog:Json:Path"] = Folder })
            .Build()
            .GetSection(CatalogOptions.SectionName);

    private static Task<List<CatalogMapResult>> MapAsync() => FragranceCatalog.MapAllAsync(Section());

    [Fact]
    public async Task Every_record_maps_into_ten_destinations_and_thirty_hotels()
    {
        var results = await MapAsync();

        results.ShouldAllBe(r => r.IsSuccess);
        results.Count(r => r.Product!.Kind == "destination").ShouldBe(10);
        results.Count(r => r.Product!.Kind == "hotel").ShouldBe(30);
        results.Select(r => r.Sku).ShouldBeUnique();
    }

    [Fact]
    public async Task Each_kind_uses_its_own_field_map()
    {
        var products = (await MapAsync()).ToDictionary(r => r.Sku!, r => r.Product!);

        var bali = products["dst-bali"];
        bali.Name.ShouldBe("Bali");
        bali.Description.ShouldStartWith("Volcanic island");
        bali.Categories.ShouldBe(["Beach"]);
        bali.Price.ShouldBe(899m);
        bali.Currency.ShouldBe("USD");
        bali.Url.ShouldBe("/destinations/bali");
        using (var attributes = JsonDocument.Parse(bali.Attributes))
        {
            attributes.RootElement.GetProperty("seasons").EnumerateArray().Select(s => s.GetString()).ShouldBe(["spring", "summer", "autumn"]);
            attributes.RootElement.GetProperty("directFromDXB").GetBoolean().ShouldBeTrue();
            attributes.RootElement.TryGetProperty("itemType", out _).ShouldBeFalse();
            attributes.RootElement.TryGetProperty("label", out _).ShouldBeFalse("label is the destination's category");
        }

        var hotel = products["htl-bali-family"];
        hotel.Description.ShouldStartWith("Garden villas");
        hotel.Categories.ShouldBeNull();
        using (var attributes = JsonDocument.Parse(hotel.Attributes))
        {
            attributes.RootElement.GetProperty("destinationId").GetString().ShouldBe("dst-bali");
            attributes.RootElement.GetProperty("kidsClub").GetBoolean().ShouldBeTrue();
        }
    }

    [Fact]
    public async Task Every_hotel_belongs_to_a_destination_of_the_fixture()
    {
        var products = (await MapAsync()).Select(r => r.Product!).ToList();
        var destinations = products.Where(p => p.Kind == "destination").Select(p => p.Sku).ToHashSet();

        foreach (var hotel in products.Where(p => p.Kind == "hotel"))
        {
            using var attributes = JsonDocument.Parse(hotel.Attributes);
            destinations.ShouldContain(attributes.RootElement.GetProperty("destinationId").GetString()!);
        }

        products.Where(p => p.Kind == "hotel")
            .GroupBy(p => JsonDocument.Parse(p.Attributes).RootElement.GetProperty("destinationId").GetString())
            .ShouldAllBe(g => g.Count() == 3);
    }

    [Fact]
    public void The_example_configures_per_kind_embedding_and_filterable_attributes()
    {
        var options = JsonCatalogServiceCollectionExtensions.BindCatalogOptions(Section());

        options.FieldMap.Kind.ShouldBe("itemType");
        options.FieldMap.Brand.ShouldBeNull();
        options.Kinds.Keys.ShouldBe(["destination", "hotel"], ignoreOrder: true);
        new ProductEmbeddingText(options).FieldsFor("hotel").ShouldBe(["name", "popularOptions", "description"]);
        options.AllFilterableAttributes.ShouldContain("destinationId");
        options.AllFilterableAttributes.ShouldContain("seasons");
    }
}
