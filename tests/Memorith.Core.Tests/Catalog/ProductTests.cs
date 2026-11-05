using Memorith.Core.Catalog;
using Shouldly;

namespace Memorith.Core.Tests.Catalog;

public class ProductTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);

    private static ProductData Data(string hash = "h1", bool? isActive = null, bool? inStock = null) => new()
    {
        Sku = "A-1",
        Name = "Amber",
        Categories = ["Perfumes"],
        Price = 85m,
        IsActive = isActive,
        InStock = inStock,
        Attributes = """{"origin":"X"}""",
        ContentHash = hash,
    };

    [Fact]
    public void A_new_product_copies_the_mapped_data()
    {
        var product = new Product(Guid.NewGuid(), Guid.NewGuid(), "json", Data(), Now);

        product.Sku.ShouldBe("A-1");
        product.Source.ShouldBe("json");
        product.Categories.ShouldBe(["Perfumes"]);
        product.Attributes.ShouldBe("""{"origin":"X"}""");
        product.CreatedAt.ShouldBe(Now);
        product.UpdatedAt.ShouldBe(Now);
    }

    [Fact]
    public void Apply_changes_nothing_when_the_hash_is_unchanged()
    {
        var product = new Product(Guid.NewGuid(), Guid.NewGuid(), "json", Data(), Now);

        product.Apply("json", Data() with { Name = "Other" }, Now.AddHours(1)).ShouldBeFalse();
        product.Name.ShouldBe("Amber");
        product.UpdatedAt.ShouldBe(Now);

        product.Apply("json", Data("h2") with { Name = "Other" }, Now.AddHours(1)).ShouldBeTrue();
        product.Name.ShouldBe("Other");
        product.ContentHash.ShouldBe("h2");
        product.UpdatedAt.ShouldBe(Now.AddHours(1));
        product.CreatedAt.ShouldBe(Now);
    }

    [Fact]
    public void Apply_refuses_another_sku()
    {
        var product = new Product(Guid.NewGuid(), Guid.NewGuid(), "json", Data(), Now);

        Should.Throw<InvalidOperationException>(() => product.Apply("json", Data("h2") with { Sku = "B" }, Now));
    }

    [Theory]
    [InlineData(null, null, true)]
    [InlineData(true, null, true)]
    [InlineData(false, null, false)]
    [InlineData(null, false, false)]
    [InlineData(true, true, true)]
    public void Unknown_activity_and_stock_count_as_available(bool? isActive, bool? inStock, bool available) =>
        new Product(Guid.NewGuid(), Guid.NewGuid(), "json", Data(isActive: isActive, inStock: inStock), Now)
            .IsAvailable.ShouldBe(available);
}
