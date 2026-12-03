using System.Text.Json;
using Memorith.Core.Catalog;
using Shouldly;

namespace Memorith.Core.Tests.Catalog;

/// <summary>Item kinds in the catalog (T3c.4): where the kind comes from, and per-kind field maps and embedding fields.</summary>
public class ItemKindMappingTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 25, 12, 0, 0, TimeSpan.Zero);

    private static CatalogOptions Travel()
    {
        var options = new CatalogOptions
        {
            FieldMap = new CatalogFieldMap { Id = "id", Kind = "itemType", Name = "title", Categories = null },
        };
        var destination = new CatalogKindOptions { FieldMap = new CatalogFieldMapOverride { Description = "shortDescription", Categories = "label" } };
        destination.Embedding.Fields.AddRange(["name", "categories", "continent"]);
        destination.FilterableAttributes.AddRange(["seasons", "familyFriendly"]);
        var hotel = new CatalogKindOptions { FieldMap = new CatalogFieldMapOverride { Price = "" } };
        hotel.FilterableAttributes.AddRange(["kidsClub", "familyFriendly", "destinationId"]);
        options.Kinds["Destination"] = destination;
        options.Kinds["hotel"] = hotel;
        options.FilterableAttributes.Add("label");
        return options;
    }

    private static CatalogMapResult Map(CatalogOptions options, string json, string? sourceKind = null)
    {
        using var document = JsonDocument.Parse(json);
        return new CatalogFieldMapper(options).Map(CatalogRecord.Read("test[0]", document.RootElement.Clone(), sourceKind));
    }

    [Fact]
    public void The_kind_field_picks_the_kinds_field_map_and_is_stored_in_lower_case()
    {
        var result = Map(Travel(), """
            { "id": "dst-bali", "itemType": "Destination", "title": "Bali", "shortDescription": "Island", "description": "Long text", "label": "Beach", "continent": "Asia" }
            """);

        var product = result.Product.ShouldNotBeNull();
        product.Kind.ShouldBe("destination");
        product.Description.ShouldBe("Island");
        product.Categories.ShouldBe(["Beach"]);
        using var attributes = JsonDocument.Parse(product.Attributes);
        attributes.RootElement.TryGetProperty("itemType", out _).ShouldBeFalse("the kind field is promoted, not an attribute");
        attributes.RootElement.GetProperty("description").GetString().ShouldBe("Long text", "unmapped for this kind, so kept as an attribute");
        attributes.RootElement.TryGetProperty("shortDescription", out _).ShouldBeFalse();
    }

    [Fact]
    public void An_empty_override_unmaps_a_field_for_that_kind_only()
    {
        var hotel = Map(Travel(), """{ "id": "h1", "itemType": "hotel", "title": "Palm", "price": 120 }""").Product.ShouldNotBeNull();
        hotel.Price.ShouldBeNull();
        JsonDocument.Parse(hotel.Attributes).RootElement.GetProperty("price").GetDecimal().ShouldBe(120m);

        var other = Map(Travel(), """{ "id": "x1", "itemType": "excursion", "title": "Boat", "price": 40 }""").Product.ShouldNotBeNull();
        other.Kind.ShouldBe("excursion", "a kind without overrides uses the base map");
        other.Price.ShouldBe(40m);
    }

    [Fact]
    public void The_kind_falls_back_to_the_source_then_to_the_default()
    {
        var options = Travel();
        options.DefaultKind = "Hotel";

        Map(options, """{ "id": "a", "itemType": "destination" }""", sourceKind: "hotel").Product!.Kind.ShouldBe("destination");
        Map(options, """{ "id": "b" }""", sourceKind: "Destination").Product!.Kind.ShouldBe("destination");
        Map(options, """{ "id": "c", "itemType": " " }""").Product!.Kind.ShouldBe("hotel");
        Map(new CatalogOptions(), """{ "sku": "d" }""").Product!.Kind.ShouldBeNull("a catalog without kinds");
    }

    [Fact]
    public void A_bad_kind_fails_the_record()
    {
        Map(Travel(), """{ "id": "a", "itemType": { "x": 1 } }""").Errors.ShouldHaveSingleItem().ShouldStartWith("itemType: expected a string");
        Map(Travel(), $$"""{ "id": "a", "itemType": "{{new string('k', 65)}}" }""").Errors.ShouldHaveSingleItem().ShouldContain("longer than 64");
    }

    [Fact]
    public void The_kind_is_hashed_only_when_set()
    {
        const string record = """{ "sku": "S1", "name": "Amber" }""";
        var plain = Map(new CatalogOptions(), record).Product!;
        var withKind = Map(new CatalogOptions { DefaultKind = "product" }, record).Product!;

        withKind.ContentHash.ShouldNotBe(plain.ContentHash);
        Map(new CatalogOptions(), record).Product!.ContentHash.ShouldBe(plain.ContentHash);
    }

    [Fact]
    public void Each_kind_has_its_own_embedding_fields_and_all_filterable_attributes_are_combined()
    {
        var options = Travel();
        var text = new ProductEmbeddingText(options);
        var destination = new Product(Guid.NewGuid(), Guid.NewGuid(), "json", new ProductData
        {
            Sku = "dst-bali",
            Name = "Bali",
            Categories = ["Beach"],
            Description = "Island",
            Kind = "destination",
            Attributes = """{"continent":"Asia"}""",
            ContentHash = "h",
        }, Now);
        var hotel = new Product(Guid.NewGuid(), Guid.NewGuid(), "json", new ProductData { Sku = "h1", Name = "Palm", Description = "Pool", Kind = "hotel", ContentHash = "h" }, Now);

        text.Build(destination).ShouldBe("Bali\ncategories: Beach\ncontinent: Asia");
        text.Build(hotel).ShouldBe("Palm\ndescription: Pool", "no fields of its own: the default fields");
        text.FieldsFor("DESTINATION").ShouldBe(["name", "categories", "continent"]);

        options.AllFilterableAttributes.ShouldBe(["label", "seasons", "familyFriendly", "kidsClub", "destinationId"]);
        options.ForKind("destination").FilterableAttributes.ShouldBe(["seasons", "familyFriendly"]);
        options.ForKind("unknown").ShouldBeSameAs(options);
    }
}
