using Memorith.Core.Cdp;
using Memorith.Core.Insights;
using Memorith.Core.Verticals;
using Memorith.TestKit.Verticals;
using Shouldly;

namespace Memorith.Core.Tests.Insights;

/// <summary>The pure parts of the Insights API (T4d.9): segments from a trait snapshot, the period, the minimum group size.</summary>
public sealed class TraitSegmentsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Travel_traits_become_segments_except_the_date()
    {
        TraitSegments.Of(TestVerticals.Travel).Select(t => t.Key).ShouldBe(["diet", "maxLayover", "occasion", "season", "travelParty"], ignoreOrder: true);
    }

    [Fact]
    public void A_snapshot_becomes_one_lower_case_segment_per_trait_value()
    {
        var snapshot = new CdpTraitSnapshot(new Dictionary<string, object>
        {
            ["travelParty"] = "friends",
            ["diet"] = "  Vegetarian ",
            ["maxLayover"] = 2.0,
            ["lastMemoryUpdate"] = "2026-12-24T11:00:00Z",
            ["unknown"] = "ignored",
        });

        TraitSegments.From(snapshot, TestVerticals.Travel.CdpTraits).ShouldBe(
        [
            new TraitMembership("diet", "vegetarian"),
            new TraitMembership("maxLayover", "2"),
            new TraitMembership("travelParty", "friends"),
        ]);
    }

    [Fact]
    public void A_list_trait_makes_one_segment_per_listed_value()
    {
        CdpTrait[] traits =
        [
            new("brands", CdpTraitSource.Fact, "brand", CdpTraitReduction.Top, 3, CdpTraitValueType.List),
            new("vip", CdpTraitSource.Fact, "vip", CdpTraitReduction.Latest, 1, CdpTraitValueType.Boolean),
        ];
        var snapshot = new CdpTraitSnapshot(new Dictionary<string, object> { ["brands"] = "Acme|Zenith| |acme", ["vip"] = true });

        TraitSegments.From(snapshot, traits).ShouldBe(
        [
            new TraitMembership("brands", "acme"),
            new TraitMembership("brands", "zenith"),
            new TraitMembership("vip", "true"),
        ]);
    }

    [Fact]
    public void Long_values_are_cut_and_blank_ones_dropped()
    {
        TraitSegments.Normalize(new string('x', 300))!.Length.ShouldBe(TraitSegments.MaxValueLength);
        TraitSegments.Normalize("   ").ShouldBeNull();
        TraitSegments.Normalize(null).ShouldBeNull();
    }

    [Theory]
    [InlineData(19, 20, null)]
    [InlineData(0, 20, null)]
    [InlineData(20, 20, 20)]
    [InlineData(4, 3, 4)]
    public void Counts_below_the_minimum_are_hidden(long count, int min, int? expected) =>
        SegmentPrivacy.Visible(count, min).ShouldBe(expected);

    [Theory]
    [InlineData(null, 7 * 24)]
    [InlineData("7d", 7 * 24)]
    [InlineData("24h", 24)]
    [InlineData("90m", 1.5)]
    [InlineData("2026-12-20", 4 * 24 + 12)]
    [InlineData("2026-12-23T12:00:00Z", 24)]
    [InlineData("2026-12-23T14:00:00+02:00", 24)]
    public void Since_accepts_durations_and_dates(string? text, double hoursBack)
    {
        InsightsPeriod.TryParseSince(text, Now, TimeSpan.FromDays(90), out var since, out var error).ShouldBeTrue(error);
        (Now - since).TotalHours.ShouldBe(hoursBack, 0.0001);
    }

    [Theory]
    [InlineData("soon")]
    [InlineData("0d")]
    [InlineData("-3d")]
    [InlineData("7w")]
    [InlineData("2027-01-01")]
    [InlineData("91d")]
    public void Since_rejects_bad_future_and_too_old_periods(string text)
    {
        InsightsPeriod.TryParseSince(text, Now, TimeSpan.FromDays(90), out _, out var error).ShouldBeFalse();
        error.ShouldNotBeNullOrWhiteSpace();
    }
}
