using Memorith.Core.Recommendations;
using Memorith.TestKit.Recommendations;
using Shouldly;
using static Memorith.TestKit.Recommendations.RecommendationTestData;

namespace Memorith.Core.Tests.Recommendations;

public class HardFilterTests
{
    private static FilterContext Context(
        ProfileFilters? filters = null,
        RecommendationSettings? settings = null,
        string? contextSku = null) =>
        new(TenantId, filters is null ? null : RecommendationTestData.Profile(filters), contextSku, settings ?? RecommendationSettings.Default);

    private static Dictionary<string, IReadOnlyList<string>> Attrs(params (string Key, string[] Values)[] pairs) =>
        pairs.ToDictionary(p => p.Key, p => (IReadOnlyList<string>)p.Values, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void Visibility_drops_another_tenants_product()
    {
        var reason = new VisibilityFilter().Check(Product("A", tenantId: Guid.NewGuid()), Context());

        reason.ShouldNotBeNull().Code.ShouldBe(FilterReasonCode.OtherTenant);
    }

    [Fact]
    public void Visibility_drops_removed_products()
    {
        var reason = new VisibilityFilter().Check(Product("A", removedAt: Now.AddDays(-1)), Context());

        reason.ShouldNotBeNull().Code.ShouldBe(FilterReasonCode.Removed);
    }

    [Fact]
    public void Visibility_drops_hidden_skus_and_categories()
    {
        var settings = RecommendationSettings.Default with { HiddenSkus = ["SECRET"], HiddenCategories = ["samples"] };

        new VisibilityFilter().Check(Product("SECRET"), Context(settings: settings)).ShouldNotBeNull()
            .ShouldBe(new FilterReason(FilterReasonCode.Hidden, "sku SECRET is hidden"));
        new VisibilityFilter().Check(Product("B", categories: ["Fragrance", "Samples"]), Context(settings: settings)).ShouldNotBeNull()
            .ShouldBe(new FilterReason(FilterReasonCode.Hidden, "category Samples is hidden"));
        new VisibilityFilter().Check(Product("secret"), Context(settings: settings)).ShouldBeNull("SKUs compare exactly");
        new VisibilityFilter().Check(Product("C", categories: ["Fragrance"]), Context(settings: settings)).ShouldBeNull();
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Active_filter_drops_only_known_inactive(bool? isActive, bool dropped)
    {
        var reason = new ActiveFilter().Check(Product("A", isActive: isActive), Context());

        (reason?.Code == FilterReasonCode.Inactive).ShouldBe(dropped);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Stock_filter_treats_unknown_as_available(bool? inStock, bool dropped)
    {
        var reason = new InStockFilter().Check(Product("A", inStock: inStock), Context());

        (reason?.Code == FilterReasonCode.OutOfStock).ShouldBe(dropped);
    }

    [Fact]
    public void Context_product_is_never_recommended()
    {
        new ContextProductFilter().Check(Product("PDP-1"), Context(contextSku: " PDP-1 ")).ShouldNotBeNull()
            .Code.ShouldBe(FilterReasonCode.ContextProduct);
        new ContextProductFilter().Check(Product("OTHER"), Context(contextSku: "PDP-1")).ShouldBeNull();
        new ContextProductFilter().Check(Product("PDP-1"), Context()).ShouldBeNull();
    }

    [Fact]
    public void Already_bought_is_dropped_unless_consumable_or_disabled()
    {
        var filters = new ProfileFilters { AlreadyBought = ["BOUGHT"] };
        var consumable = RecommendationSettings.Default with { ConsumableCategories = ["Refills"] };

        new AlreadyBoughtFilter().Check(Product("BOUGHT", categories: ["Fragrance"]), Context(filters)).ShouldNotBeNull()
            .ShouldBe(new FilterReason(FilterReasonCode.AlreadyBought, "sku BOUGHT already ordered"));
        new AlreadyBoughtFilter().Check(Product("BOUGHT", categories: ["refills"]), Context(filters, consumable)).ShouldBeNull();
        new AlreadyBoughtFilter().Check(Product("BOUGHT"), Context(filters, RecommendationSettings.Default with { ExcludeAlreadyBought = false }))
            .ShouldBeNull();
        new AlreadyBoughtFilter().Check(Product("NEW"), Context(filters)).ShouldBeNull();
    }

    [Theory]
    [InlineData(150, null, FilterReasonCode.OverBudget, "price 150 > budget max 100")]
    [InlineData(150, 90, null, null)] // the sale price is what the guest pays
    [InlineData(10, null, FilterReasonCode.UnderBudget, "price 10 < budget min 20")]
    [InlineData(100, null, null, null)] // bounds are inclusive
    [InlineData(20, null, null, null)]
    public void Budget_filter_checks_the_effective_price(int price, int? sale, FilterReasonCode? code, string? detail)
    {
        var filters = new ProfileFilters { Budget = new Budget(20, 100) };

        var reason = new BudgetFilter().Check(Product("A", price: price, salePrice: sale), Context(filters));

        reason.ShouldBe(code is null ? null : new FilterReason(code.Value, detail!));
    }

    [Fact]
    public void Budget_filter_passes_unknown_prices_and_other_currencies()
    {
        var filters = new ProfileFilters { Budget = new Budget(null, 50, "EUR") };

        new BudgetFilter().Check(Product("A"), Context(filters)).ShouldBeNull();
        new BudgetFilter().Check(Product("A", price: 500, currency: "USD"), Context(filters)).ShouldBeNull();
        new BudgetFilter().Check(Product("A", price: 500, currency: "eur"), Context(filters)).ShouldNotBeNull();
        new BudgetFilter().Check(Product("A", price: 500), Context(filters)).ShouldNotBeNull("an unknown product currency is assumed to match");
    }

    [Fact]
    public void Exclusions_match_brand_category_sku_and_filterable_attributes()
    {
        var settings = RecommendationSettings.Default with { FilterableAttributes = ["material"] };
        var filters = new ProfileFilters
        {
            Exclusions =
            [
                new Exclusion("brand", "nike"),
                new Exclusion("category", "Fur"),
                new Exclusion("sku", "NOPE-1"),
                new Exclusion("material", "leather"),
                new Exclusion("origin", "France"), // not filterable: ignored
            ],
        };
        var context = Context(filters, settings);
        var filter = new ExclusionFilter();

        filter.Check(Product("A", brand: "Nike"), context).ShouldBe(new FilterReason(FilterReasonCode.Excluded, "brand = Nike"));
        filter.Check(Product("B", categories: ["Coats", " fur "]), context).ShouldBe(new FilterReason(FilterReasonCode.Excluded, "category = fur"));
        filter.Check(Product("NOPE-1"), context).ShouldBe(new FilterReason(FilterReasonCode.Excluded, "sku = NOPE-1"));
        filter.Check(Product("C", attributes: Attrs(("Material", ["Canvas", "Leather"]))), context)
            .ShouldBe(new FilterReason(FilterReasonCode.Excluded, "material = Leather"));
        filter.Check(Product("D", attributes: Attrs(("origin", ["France"]))), context).ShouldBeNull();
        filter.Check(Product("E", brand: "Nikee", attributes: Attrs(("material", ["Leatherette"]))), context).ShouldBeNull("values match whole");
    }

    [Fact]
    public void Size_filter_needs_one_matching_size_when_both_sides_have_sizes()
    {
        var filters = new ProfileFilters { Sizes = [new SizePreference("42", "Shoes"), new SizePreference("M", "Shirts")] };
        var context = Context(filters);
        var filter = new SizeFilter();

        filter.Check(Product("S1", categories: ["Shoes"], attributes: Attrs(("size", ["41", "42"]))), context).ShouldBeNull();
        filter.Check(Product("S2", categories: ["Shoes"], attributes: Attrs(("sizes", ["43", "44"]))), context)
            .ShouldBe(new FilterReason(FilterReasonCode.SizeUnavailable, "sizes 43, 44; guest wears 42"));
        filter.Check(Product("S3", categories: ["Shoes"]), context).ShouldBeNull("no size information");
        filter.Check(Product("H1", categories: ["Hats"], attributes: Attrs(("size", ["L"]))), context).ShouldBeNull("no size applies to hats");
    }

    [Fact]
    public void Size_without_category_applies_everywhere()
    {
        var context = Context(new ProfileFilters { Sizes = [new SizePreference("m")] });

        new SizeFilter().Check(Product("A", attributes: Attrs(("size", ["S", "M"]))), context).ShouldBeNull();
        new SizeFilter().Check(Product("B", attributes: Attrs(("size", ["L"]))), context).ShouldNotBeNull()
            .Code.ShouldBe(FilterReasonCode.SizeUnavailable);
    }

    [Fact]
    public void The_first_failing_filter_gives_the_reason()
    {
        var context = Context(new ProfileFilters { Budget = new Budget(null, 10) });

        HardFilters.Check(Product("A", price: 50, inStock: false), context).ShouldNotBeNull().Code.ShouldBe(FilterReasonCode.OutOfStock);
        HardFilters.Check(Product("A", price: 50), context).ShouldNotBeNull().Code.ShouldBe(FilterReasonCode.OverBudget);
        HardFilters.Check(Product("A", price: 5), context).ShouldBeNull();
    }

    [Fact]
    public void A_guest_without_a_profile_is_only_filtered_by_catalog_state()
    {
        var context = new FilterContext(TenantId, profile: null, contextSku: null, RecommendationSettings.Default);

        HardFilters.Check(Product("A", price: 9999, brand: "Any"), context).ShouldBeNull();
        HardFilters.Check(Product("A", isActive: false), context).ShouldNotBeNull();
    }
}
