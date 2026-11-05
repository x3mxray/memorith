using System.Text.Json;
using Memorith.Core.Catalog;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Memorith.Connectors.Catalog.Json.Tests;

/// <summary>Maps the synthetic fixture in <c>samples/catalog/</c> with the documented field map.</summary>
public class SampleCatalogTests
{
    private static Task<List<CatalogMapResult>> MapSamplesAsync() =>
        FragranceCatalog.MapAllAsync(FragranceCatalog.Section(FragranceCatalog.SampleFolder, "*.json;*.jsonl"));

    [Fact]
    public async Task Every_sample_file_is_read_and_good_records_are_mapped()
    {
        var results = await MapSamplesAsync();

        results.Count.ShouldBe(10);
        results.Where(r => r.IsSuccess).Select(r => r.Sku).ShouldBe(
            ["SYN-0009", "SYN-0010", "SYN-0001", "SYN-0002", "SYN-0003", "SYN-0006", "SYN-0007", "SYN-0008"]);
    }

    [Fact]
    public async Task Malformed_records_are_reported_with_their_location_and_skipped()
    {
        var failures = (await MapSamplesAsync()).Where(r => !r.IsSuccess).ToList();

        failures.Count.ShouldBe(2);
        failures[0].Location.ShouldBe("products.json[3]");
        failures[0].Errors.ShouldHaveSingleItem().ShouldStartWith("sku:");
        failures[1].Location.ShouldBe("products.json[4]");
        failures[1].Sku.ShouldBe("SYN-0005");
        failures[1].Errors.ShouldHaveSingleItem().ShouldContain("price: expected a number, got \"eighty\"");
    }

    [Fact]
    public async Task Promoted_fields_are_typed_split_fields_are_arrays_and_unknown_fields_are_attributes()
    {
        var products = (await MapSamplesAsync()).Where(r => r.IsSuccess).ToDictionary(r => r.Sku!, r => r.Product!);

        var amber = products["SYN-0001"];
        amber.Name.ShouldBe("Amber Dunes Extrait - 50 ml");
        amber.Brand.ShouldBe("Maison Fictive");
        amber.Categories.ShouldBe(["Perfumes", "Unisex"]);
        amber.Price.ShouldBe(420m);
        amber.SalePrice.ShouldBe(378m);
        amber.Currency.ShouldBe("AED");
        amber.ImageUrl.ShouldBe("https://cdn.example.com/products/syn-0001.jpg");
        amber.IsActive.ShouldBe(true);
        amber.InStock.ShouldBeNull();

        var attributes = JsonDocument.Parse(amber.Attributes).RootElement;
        attributes.GetProperty("olfactoryFamily").EnumerateArray().Select(e => e.GetString()).ShouldBe(["Ambery", "Woody"]);
        attributes.GetProperty("collection").GetString().ShouldBe("Desert Light");
        attributes.TryGetProperty("origin", out _).ShouldBeFalse("empty strings are dropped");
        attributes.TryGetProperty("searchKeywords", out _).ShouldBeFalse("ignored");
        attributes.TryGetProperty("taxonomies", out _).ShouldBeFalse("ignored");
        attributes.TryGetProperty("sku", out _).ShouldBeFalse("promoted");

        // String-typed price and boolean are coerced; an all-empty-notes record has no note attributes.
        var bakhoor = products["SYN-0003"];
        bakhoor.Price.ShouldBe(120.5m);
        bakhoor.IsActive.ShouldBe(true);
        bakhoor.Attributes.ShouldBe("""{"origin":"Imaginaria","productTypeDescription":"Bakhoor"}""");

        JsonDocument.Parse(products["SYN-0006"].Attributes).RootElement.GetProperty("giftWrapAvailable").GetBoolean().ShouldBeTrue();
        products["SYN-0007"].IsActive.ShouldBe(false);
        products.Values.Select(p => p.ContentHash).Distinct().Count().ShouldBe(products.Count);
    }

    [Fact]
    public async Task Mapping_the_same_files_twice_gives_the_same_hashes()
    {
        var first = await MapSamplesAsync();
        var second = await MapSamplesAsync();

        second.Select(r => r.Product?.ContentHash).ShouldBe(first.Select(r => r.Product?.ContentHash));
    }

    [Fact]
    public void The_documented_section_binds_including_an_explicit_null_mapping()
    {
        var section = FragranceCatalog.Section(FragranceCatalog.SampleFolder, "*.json");
        using var services = new ServiceCollection().AddJsonCatalogSource(section).BuildServiceProvider();

        var options = services.GetRequiredService<CatalogOptions>();
        options.FieldMap.Id.ShouldBe("sku");
        options.FieldMap.Image.ShouldBe("image");
        options.FieldMap.InStock.ShouldBeNull();
        options.Split.Fields.ShouldBe(["categories", "olfactoryFamily", "topNote", "middleNote", "baseNote"]);
        options.Ignore.ShouldContain("searchKeywords");

        services.GetRequiredService<ICatalogSource>().ShouldBeOfType<JsonFileCatalogSource>().Name.ShouldBe("json");
        services.GetRequiredService<CatalogFieldMapper>().ShouldNotBeNull();
    }

    [Fact]
    public void Unmapped_defaults_stay_when_the_section_omits_them() =>
        JsonCatalogServiceCollectionExtensions.BindCatalogOptions(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build())
            .FieldMap.InStock.ShouldBe("inStock");
}
