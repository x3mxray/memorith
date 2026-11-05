using Memorith.Core.Catalog;
using Shouldly;

namespace Memorith.Core.Tests.Catalog;

public class ProductEmbeddingTextTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);

    private static Product Product(string? description = "A warm amber.", decimal? price = 85m, string attributes = """{"olfactoryFamily":["Ambery","Woody"],"fragranceType":"Extrait","collection":{"name":"x"},"size":50}""") =>
        new(Guid.NewGuid(), Guid.NewGuid(), "json", new ProductData
        {
            Sku = "SYN-1",
            Name = "Amber Dunes",
            Brand = "Maison Fictive",
            Categories = ["Perfumes", "Unisex"],
            Description = description,
            Price = price,
            Attributes = attributes,
            ContentHash = Guid.NewGuid().ToString("N"),
        }, Now);

    private static ProductEmbeddingText Builder(params string[] fields)
    {
        var options = new CatalogOptions();
        options.Embedding.Fields.AddRange(fields);
        return new ProductEmbeddingText(options);
    }

    [Fact]
    public void Default_fields_are_name_brand_categories_and_description()
    {
        var builder = Builder();

        builder.Fields.ShouldBe(["name", "brand", "categories", "description"]);
        builder.Build(Product()).ShouldBe("Amber Dunes\nbrand: Maison Fictive\ncategories: Perfumes, Unisex\ndescription: A warm amber.");
    }

    [Fact]
    public void Configured_attributes_are_included_in_order_with_arrays_joined_and_names_matched_case_insensitively()
    {
        var text = Builder("name", "OLFACTORYFAMILY", "fragranceType", "size", "collection", "notThere", "description").Build(Product());

        text.ShouldBe("Amber Dunes\nOLFACTORYFAMILY: Ambery, Woody\nfragranceType: Extrait\nsize: 50\ndescription: A warm amber.");
    }

    [Fact]
    public void Missing_values_are_skipped_and_a_product_without_any_gives_an_empty_text()
    {
        Builder("brand", "description").Build(Product(description: null)).ShouldBe("brand: Maison Fictive");
        Builder("description", "origin").Build(Product(description: null, attributes: "{}")).ShouldBeEmpty();
    }

    [Fact]
    public void Fields_outside_the_list_do_not_change_the_text_or_its_hash()
    {
        var builder = Builder();
        var cheap = builder.Build(Product(price: 10m));
        var dear = builder.Build(Product(price: 999m, attributes: """{"origin":"France"}"""));

        dear.ShouldBe(cheap);
        ProductEmbeddingText.Hash(dear).ShouldBe(ProductEmbeddingText.Hash(cheap));
        ProductEmbeddingText.Hash(cheap).Length.ShouldBe(64);
        ProductEmbeddingText.Hash(builder.Build(Product(description: "Changed."))).ShouldNotBe(ProductEmbeddingText.Hash(cheap));
    }

    [Fact]
    public void Long_texts_are_truncated()
    {
        var text = Builder("description").Build(Product(description: new string('x', ProductEmbeddingText.MaxLength * 2)));

        text.Length.ShouldBe(ProductEmbeddingText.MaxLength);
    }
}
