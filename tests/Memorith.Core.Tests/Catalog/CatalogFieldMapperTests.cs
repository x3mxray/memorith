using System.Text.Json;
using Memorith.Core.Catalog;
using Shouldly;

namespace Memorith.Core.Tests.Catalog;

public class CatalogFieldMapperTests
{
    private static CatalogOptions FragranceOptions()
    {
        var options = new CatalogOptions();
        options.Split.Fields.AddRange(["categories", "olfactoryFamily", "topNote"]);
        options.Ignore.AddRange(["taxonomies", "searchKeywords"]);
        return options;
    }

    private static CatalogMapResult Map(string json, CatalogOptions? options = null)
    {
        using var document = JsonDocument.Parse(json);
        return new CatalogFieldMapper(options ?? FragranceOptions()).Map(document.RootElement.Clone(), "test[0]");
    }

    private static JsonElement Attributes(ProductData product) => JsonDocument.Parse(product.Attributes).RootElement;

    [Fact]
    public void Promoted_fields_are_typed_and_the_rest_lands_in_attributes()
    {
        var result = Map("""
            {
              "sku": " A-1 ", "name": "Amber", "description": "Warm", "brand": "Fictive",
              "categories": "Perfumes, Unisex", "price": 85.0, "salePrice": "79.50", "currency": "AED",
              "url": "https://example.com/a-1", "image": "https://example.com/a-1.jpg", "isActive": true,
              "olfactoryFamily": "Ambery, Musk", "topNote": "", "collection": null, "origin": "  ",
              "fragranceType": "Extrait", "taxonomies": null, "searchKeywords": "ignored", "giftWrap": true
            }
            """);

        result.Errors.ShouldBeEmpty();
        var product = result.Product.ShouldNotBeNull();
        product.Sku.ShouldBe("A-1");
        product.Name.ShouldBe("Amber");
        product.Description.ShouldBe("Warm");
        product.Brand.ShouldBe("Fictive");
        product.Categories.ShouldBe(["Perfumes", "Unisex"]);
        product.Price.ShouldBe(85m);
        product.SalePrice.ShouldBe(79.5m);
        product.Currency.ShouldBe("AED");
        product.Url.ShouldBe("https://example.com/a-1");
        product.ImageUrl.ShouldBe("https://example.com/a-1.jpg");
        product.IsActive.ShouldBe(true);
        product.InStock.ShouldBeNull();

        // Promoted, ignored, null and empty fields are gone; split fields are arrays; unknown fields are kept.
        product.Attributes.ShouldBe("""{"fragranceType":"Extrait","giftWrap":true,"olfactoryFamily":["Ambery","Musk"]}""");
        product.ContentHash.Length.ShouldBe(64);
    }

    [Fact]
    public void Only_the_identifier_is_required()
    {
        var product = Map("""{"sku": 102010100}""").Product.ShouldNotBeNull();

        product.Sku.ShouldBe("102010100");
        product.Name.ShouldBeNull();
        product.Price.ShouldBeNull();
        product.IsActive.ShouldBeNull();
        product.Attributes.ShouldBe("{}");
    }

    [Theory]
    [InlineData("""{"name": "No id"}""")]
    [InlineData("""{"sku": "", "name": "Empty id"}""")]
    [InlineData("""{"sku": null}""")]
    [InlineData("""{"sku": {"value": "x"}}""")]
    public void A_record_without_a_usable_identifier_is_reported(string json)
    {
        var result = Map(json);

        result.IsSuccess.ShouldBeFalse();
        result.Location.ShouldBe("test[0]");
        result.Errors.ShouldHaveSingleItem().ShouldStartWith("sku:");
    }

    [Theory]
    [InlineData("""{"sku": "A", "price": "eighty"}""", "price:")]
    [InlineData("""{"sku": "A", "price": {"amount": 1}}""", "price:")]
    [InlineData("""{"sku": "A", "salePrice": -1}""", "salePrice:")]
    [InlineData("""{"sku": "A", "isActive": "maybe"}""", "isActive:")]
    [InlineData("""{"sku": "A", "name": ["x"]}""", "name:")]
    [InlineData("""{"sku": "A", "categories": [{"id": 1}]}""", "categories:")]
    public void A_value_that_cannot_be_coerced_fails_the_record_and_names_the_field(string json, string field)
    {
        var result = Map(json);

        result.IsSuccess.ShouldBeFalse();
        result.Sku.ShouldBe("A");
        result.Errors.ShouldHaveSingleItem().ShouldStartWith(field);
    }

    [Fact]
    public void All_errors_of_a_record_are_reported_together()
    {
        var result = Map("""{"price": "x", "isActive": "x"}""");

        result.Errors.Count.ShouldBe(3);
    }

    [Theory]
    [InlineData("\"true\"", true)]
    [InlineData("\"No\"", false)]
    [InlineData("1", true)]
    [InlineData("0", false)]
    [InlineData("false", false)]
    public void Booleans_are_coerced_from_strings_and_numbers(string raw, bool expected) =>
        Map($$"""{"sku": "A", "isActive": {{raw}}}""").Product!.IsActive.ShouldBe(expected);

    [Fact]
    public void Numbers_are_coerced_from_strings_with_the_invariant_culture()
    {
        var product = Map("""{"sku": "A", "price": "1,250.00", "salePrice": " 99.9 "}""").Product!;

        product.Price.ShouldBe(1250m);
        product.SalePrice.ShouldBe(99.9m);
    }

    [Fact]
    public void Categories_can_be_an_array_and_are_not_split_unless_listed()
    {
        var options = new CatalogOptions();
        Map("""{"sku": "A", "categories": ["Oils", "", "Gifts"]}""", options).Product!.Categories.ShouldBe(["Oils", "Gifts"]);
        Map("""{"sku": "A", "categories": "Oils, Gifts"}""", options).Product!.Categories.ShouldBe(["Oils, Gifts"]);
        Map("""{"sku": "A", "categories": " , "}""", FragranceOptions()).Product!.Categories.ShouldBeNull();
    }

    [Fact]
    public void Split_uses_the_configured_separator_and_drops_empty_items()
    {
        var options = new CatalogOptions();
        options.Split.Separator = "|";
        options.Split.Fields.AddRange(["notes", "empty"]);

        var product = Map("""{"sku": "A", "notes": " Rose | | Oud |", "other": "a|b", "empty": " | "}""", options).Product!;

        product.Attributes.ShouldBe("""{"notes":["Rose","Oud"],"other":"a|b"}""");
    }

    [Fact]
    public void Nested_attributes_are_normalized_recursively()
    {
        var product = Map("""{"sku": "A", "size": {"value": 50.0, "unit": "ml", "note": ""}, "tags": ["", null, "new"], "empty": {"a": null}}""").Product!;

        product.Attributes.ShouldBe("""{"size":{"unit":"ml","value":50},"tags":["new"]}""");
    }

    [Fact]
    public void Non_ascii_text_is_kept_readable_in_attributes()
    {
        var options = new CatalogOptions();
        var product = Map("""{"sku": "A", "searchKeywords": "عطر, عنبر"}""", options).Product!;

        Attributes(product).GetProperty("searchKeywords").GetString().ShouldBe("عطر, عنبر");
        product.Attributes.ShouldContain("عطر");
    }

    [Fact]
    public void A_different_field_map_works_without_code_changes()
    {
        var options = new CatalogOptions
        {
            FieldMap = new CatalogFieldMap
            {
                Id = "productId",
                Name = "title",
                Brand = "$.vendor.name",
                Categories = "tags",
                Price = "pricing.amount",
                Currency = "pricing.currency",
                Description = null,
                SalePrice = null,
                Url = null,
                Image = null,
                IsActive = "published",
                InStock = "available",
            },
        };

        var result = Map("""
            {
              "productId": "SHIRT-42", "title": "Linen shirt", "vendor": {"name": "Northwind"},
              "tags": ["Shirts", "Men"], "pricing": {"amount": "49.90", "currency": "EUR"},
              "published": "yes", "available": false, "size": ["S", "M", "L"], "colour": "Sand", "sku": "legacy-1"
            }
            """, options);

        var product = result.Product.ShouldNotBeNull();
        product.Sku.ShouldBe("SHIRT-42");
        product.Name.ShouldBe("Linen shirt");
        product.Brand.ShouldBe("Northwind");
        product.Categories.ShouldBe(["Shirts", "Men"]);
        product.Price.ShouldBe(49.9m);
        product.Currency.ShouldBe("EUR");
        product.IsActive.ShouldBe(true);
        product.InStock.ShouldBe(false);

        // Nested paths leave their parent object in attributes; an unmapped "sku" is just an attribute here.
        var attributes = Attributes(product);
        attributes.GetProperty("colour").GetString().ShouldBe("Sand");
        attributes.GetProperty("sku").GetString().ShouldBe("legacy-1");
        attributes.GetProperty("size").GetArrayLength().ShouldBe(3);
        attributes.TryGetProperty("productId", out _).ShouldBeFalse();
        attributes.TryGetProperty("tags", out _).ShouldBeFalse();
        attributes.TryGetProperty("pricing", out _).ShouldBeTrue();
    }

    [Fact]
    public void Field_names_are_matched_case_insensitively_and_attributes_keep_source_names()
    {
        var product = Map("""{"SKU": "A", "Name": "Amber", "OlfactoryFamily": "Woody, Oud"}""").Product!;

        product.Sku.ShouldBe("A");
        product.Name.ShouldBe("Amber");
        product.Attributes.ShouldBe("""{"OlfactoryFamily":["Woody","Oud"]}""");
    }

    [Fact]
    public void The_content_hash_ignores_field_order_whitespace_and_number_formatting()
    {
        var a = Map("""{"sku": "A", "name": "Amber", "price": 85.0, "origin": "X", "collection": "Y", "topNote": "Rose,Oud"}""").Product!;
        var b = Map("""{"collection": "Y ", "topNote": " Rose , Oud", "price": "85", "origin": "X", "name": "Amber", "sku": "A", "fragranceType": ""}""").Product!;

        b.ContentHash.ShouldBe(a.ContentHash);
        b.Attributes.ShouldBe(a.Attributes);
    }

    [Theory]
    [InlineData("""{"sku": "A", "name": "Amber", "price": 86}""")]
    [InlineData("""{"sku": "A", "name": "Amber", "price": 85, "origin": "X"}""")]
    [InlineData("""{"sku": "A", "name": "Amber", "price": 85, "isActive": false}""")]
    [InlineData("""{"sku": "B", "name": "Amber", "price": 85}""")]
    public void The_content_hash_changes_when_any_field_changes(string changed)
    {
        var baseline = Map("""{"sku": "A", "name": "Amber", "price": 85}""").Product!;

        Map(changed).Product!.ContentHash.ShouldNotBe(baseline.ContentHash);
    }

    [Fact]
    public void A_non_object_record_is_reported()
    {
        Map("[1, 2]").Errors.ShouldHaveSingleItem().ShouldContain("not an object");
    }

    [Fact]
    public void A_failed_source_record_maps_to_a_failed_result()
    {
        var result = new CatalogFieldMapper(new CatalogOptions()).Map(CatalogRecord.Failed("f.jsonl:3", "invalid JSON"));

        result.IsSuccess.ShouldBeFalse();
        result.Location.ShouldBe("f.jsonl:3");
        result.Errors.ShouldBe(["invalid JSON"]);
    }

    [Fact]
    public void Invalid_options_are_rejected_up_front()
    {
        Should.Throw<ArgumentException>(() => new CatalogFieldMapper(new CatalogOptions { FieldMap = new CatalogFieldMap { Id = " " } }));

        var mappedAndIgnored = new CatalogOptions();
        mappedAndIgnored.Ignore.Add("Price");
        Should.Throw<ArgumentException>(() => new CatalogFieldMapper(mappedAndIgnored)).Message.ShouldContain("price");

        Should.Throw<ArgumentException>(() => new CatalogFieldMapper(new CatalogOptions { FieldMap = new CatalogFieldMap { Name = "a..b" } }));
    }

    [Fact]
    public void Attribute_numbers_are_written_without_trailing_zeros() =>
        Map("""{"sku": "A", "volume": 50.000, "count": 3}""").Product!.Attributes.ShouldBe("""{"count":3,"volume":50}""");
}
