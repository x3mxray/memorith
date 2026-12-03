using Memorith.Core.Recommendations;
using Memorith.TestKit;
using Memorith.TestKit.Recommendations;
using Shouldly;
using static Memorith.TestKit.Recommendations.RecommendationTestData;

namespace Memorith.Core.Tests.Recommendations;

/// <summary>Kind-scoped slots and the context relation (T3c.4).</summary>
public class ItemKindTests
{
    private static readonly RecommendationSettings Destinations = RecommendationSettings.Default with { Kinds = ["destination"] };

    private static readonly RecommendationSettings DestinationHotels = RecommendationSettings.Default with
    {
        Kinds = ["hotel"],
        ContextRelation = "destinationId",
    };

    [Fact]
    public void A_slot_with_kinds_keeps_only_those_kinds()
    {
        var context = new FilterContext(TenantId, null, null, Destinations);

        HardFilters.Check(Product("D", kind: "destination"), context).ShouldBeNull();
        HardFilters.Check(Product("D2", kind: "Destination"), context).ShouldBeNull("kinds compare ignoring case");
        HardFilters.Check(Product("H", kind: "hotel"), context).ShouldBe(new FilterReason(FilterReasonCode.WrongKind, "kind hotel is not destination"));
        HardFilters.Check(Product("X"), context)!.Code.ShouldBe(FilterReasonCode.WrongKind, "an item without a kind passes only a slot without kinds");
    }

    [Fact]
    public void A_slot_without_kinds_keeps_every_kind()
    {
        var context = new FilterContext(TenantId, null, null, RecommendationSettings.Default);

        HardFilters.Check(Product("H", kind: "hotel"), context).ShouldBeNull();
        HardFilters.Check(Product("X"), context).ShouldBeNull();
    }

    [Fact]
    public void A_context_relation_keeps_only_items_related_to_the_context_item()
    {
        var context = new FilterContext(TenantId, null, "dst-bali", DestinationHotels);

        HardFilters.Check(Hotel("H1", "dst-bali"), context).ShouldBeNull();
        HardFilters.Check(Hotel("H2", "DST-BALI"), context).ShouldBeNull("ids compare ignoring case");
        HardFilters.Check(Hotel("H3", "dst-lisbon", "dst-bali"), context).ShouldBeNull("one of several values is enough");
        HardFilters.Check(Hotel("H4", "dst-lisbon"), context).ShouldBe(new FilterReason(FilterReasonCode.Unrelated, "destinationId is not dst-bali"));
        HardFilters.Check(Product("H5", kind: "hotel"), context)!.Code.ShouldBe(FilterReasonCode.Unrelated);
    }

    [Fact]
    public void Without_a_context_the_relation_does_not_restrict()
    {
        var context = new FilterContext(TenantId, null, null, DestinationHotels);

        HardFilters.Check(Hotel("H4", "dst-lisbon"), context).ShouldBeNull();
    }

    [Fact]
    public void Kinds_and_the_relation_resolve_from_slot_options()
    {
        var options = new RecommendationOptions();
        var slot = new SlotOptions { ContextRelation = " destinationId " };
        slot.Kinds.AddRange(["Hotel", " "]);
        slot.Candidates.Related = 12;
        options.Slots["destination-hotels"] = slot;

        var settings = options.Resolve(TenantId, "destination-hotels");
        settings.Kinds.ShouldBe(["hotel"]);
        settings.ContextRelation.ShouldBe("destinationId");
        settings.Candidates.Related.ShouldBe(12);

        var other = options.Resolve(TenantId, "home");
        other.Kinds.ShouldBeEmpty();
        other.ContextRelation.ShouldBeNull();
        other.Candidates.Related.ShouldBe(CandidateLimits.Default.Related);
    }

    [Fact]
    public async Task The_engine_serves_only_the_slots_kinds_and_the_context_items_relatives()
    {
        ProductSnapshot[] items =
        [
            Product("dst-bali", kind: "destination"),
            Product("dst-lisbon", kind: "destination"),
            Hotel("htl-bali-1", "dst-bali"),
            Hotel("htl-bali-2", "dst-bali"),
            Hotel("htl-lisbon-1", "dst-lisbon"),
        ];
        var popular = new InMemoryPopularCandidateProvider(CandidateSource.Popular, items.Select((p, i) => (p, (double)(10 - i))));

        var home = await Engine(Destinations, popular).RecommendAsync(Request(slot: "home-destinations"), TestContext.Current.CancellationToken);
        home.Items.Select(i => i.Product.Sku).ShouldBe(["dst-bali", "dst-lisbon"]);
        home.FilteredOut.ShouldAllBe(f => f.Reason.Code == FilterReasonCode.WrongKind);

        var hotels = await Engine(DestinationHotels, popular)
            .RecommendAsync(Request(slot: "destination-hotels", contextSku: "dst-bali"), TestContext.Current.CancellationToken);
        hotels.Items.Select(i => i.Product.Sku).ShouldBe(["htl-bali-1", "htl-bali-2"]);
        hotels.FilteredOut.Single(f => f.Product.Sku == "htl-lisbon-1").Reason.Code.ShouldBe(FilterReasonCode.Unrelated);
    }

    private static RecommendationEngine Engine(RecommendationSettings settings, params ICandidateProvider[] providers) =>
        new(providers, new FixedSettingsProvider(settings), null, new FakeClock(Now));

    private static ProductSnapshot Hotel(string sku, params string[] destinations) =>
        Product(sku, kind: "hotel", attributes: new(StringComparer.OrdinalIgnoreCase) { ["destinationId"] = destinations });
}
