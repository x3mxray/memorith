using System.Text.RegularExpressions;
using Memorith.Core.Memory;
using Memorith.Core.Recommendations;
using Memorith.Core.Signals;
using Memorith.Core.Verticals;
using Memorith.TestKit.Verticals;
using Shouldly;

namespace Memorith.Core.Tests.Verticals;

/// <summary>
/// The built-in packs: <c>retail</c> holds exactly what the code hard-coded before T3c.1, so retail behaviour is
/// unchanged; <c>travel</c> is a valid pack with its own vocabulary.
/// </summary>
public class BuiltInPackTests
{
    [Fact]
    public void Retail_predicates_mean_what_the_code_hard_coded()
    {
        var predicates = TestVerticals.Retail.Predicates;

        // The old FactDecisionRules / GuestProfileComposer lists.
        new[] { "prefers", "likes", "wants" }.ShouldAllBe(p => predicates.IsPositive(p));
        new[] { "avoids", "dislikes" }.ShouldAllBe(p => predicates.IsNegative(p));
        predicates.IsSingleValued("is").ShouldBeTrue();
        predicates.SemanticsOf("owns").ShouldBe(PredicateSemantics.Experienced);
        predicates.SemanticsOf("shops_for").ShouldBe(PredicateSemantics.Neutral);

        // The extraction.v2 schema's predicate enum, as a set.
        predicates.Extractable.ShouldBe(["avoids", "is", "owns", "prefers", "shops_for", "wants"]);
    }

    [Fact]
    public void Retail_switches_on_budget_and_sizes_and_keeps_gift_facts_as_context()
    {
        TestVerticals.Retail.Features.ShouldBe(new PackFeatures(Budget: true, Sizes: true));
        TestVerticals.Retail.AboutOthers.ShouldBe(AboutPolicy.Context);
        TestVerticals.Retail.ItemKinds.ShouldHaveSingleItem().Name.ShouldBe("product");
    }

    [Fact]
    public void Retail_explanations_are_the_built_in_texts() =>
        TestVerticals.Retail.Explanations.OrderBy(e => e.Key, StringComparer.Ordinal)
            .ShouldBe(ExplanationTemplates.Defaults.OrderBy(e => e.Key, StringComparer.Ordinal));

    [Fact]
    public void Travel_has_its_own_vocabulary_and_kinds()
    {
        var travel = TestVerticals.Travel;

        travel.Predicates.SemanticsOf("visited").ShouldBe(PredicateSemantics.Experienced);
        travel.Predicates.IsPositive("plans").ShouldBeTrue();
        travel.Predicates.Contains("shops_for").ShouldBeFalse();
        travel.AboutOthers.ShouldBe(AboutPolicy.Companion);
        travel.Features.ShouldBe(new PackFeatures(Budget: true, Sizes: false));
        travel.ItemKinds.Select(k => k.Name).ShouldBe(["destination", "hotel"]);
        travel.ItemKinds.Single(k => k.Name == "hotel").Attributes.ShouldContain("kidsClub");
        travel.Explanations[ExplanationTemplates.Popular].ShouldBe("Popular with travellers right now");
        travel.Explanations.ShouldNotContainKey(ExplanationTemplates.BoughtTogether);
    }

    /// <summary>
    /// The retail pack's phrases replace the old <c>OrderStatusPattern</c> regex. This is that regex, kept here only
    /// to prove the phrases skip exactly the same texts.
    /// </summary>
    [Theory]
    [InlineData("Where is my order?")]
    [InlineData("where's my parcel")]
    [InlineData("WHERES MY DELIVERY")]
    [InlineData("Can you give me my tracking number please")]
    [InlineData("track my package")]
    [InlineData("Tracking my order 1234")]
    [InlineData("what's the order status")]
    [InlineData("my order #1234")]
    [InlineData("my order # 1234")]
    [InlineData("order #")]
    [InlineData("When will it arrive?")]
    [InlineData("when will the order be delivered")]
    [InlineData("has my order been sent yet")]
    [InlineData("refund status please")]
    [InlineData("I want to cancel my order")]
    [InlineData("send me a return label")]
    [InlineData("border status report")]
    [InlineData("reorder status")]
    [InlineData("order statuses")]
    [InlineData("where is my orders")]
    [InlineData("tracking_number")]
    [InlineData("Where’s my order")]
    [InlineData("I love minimalist watches")]
    public void Retail_phrases_match_what_the_order_status_regex_matched(string text) =>
        PhraseMatcher.ContainsAny(text, TestVerticals.Retail.PreFilterPhrases).ShouldBe(OldOrderStatusPattern.IsMatch(text));

    [Fact]
    public void The_pre_filter_uses_the_packs_phrases()
    {
        const string text = "What is my booking status for next week?";

        ExtractionPreFilter.IsWorthExtracting(text, TestVerticals.Retail.PreFilterPhrases).ShouldBeTrue();
        ExtractionPreFilter.IsWorthExtracting(text, ["booking status"]).ShouldBeFalse();
        ExtractionPreFilter.IsWorthExtracting("What is my booking status? I love beach resorts", ["booking status"]).ShouldBeTrue();
    }

    [Theory]
    [InlineData("What's the status of my booking? The reference is SKW4821.")]
    [InlineData("My flight is delayed by three hours, what are my options?")]
    [InlineData("When will I get the refund for the cancelled hotel?")]
    [InlineData("Can you resend my booking confirmation email?")]
    [InlineData("What is the check-in time at the hotel?")]
    [InlineData("Where can I download the boarding pass?")]
    public void Travel_service_status_talk_is_not_worth_extracting(string text)
    {
        ExtractionPreFilter.IsWorthExtracting(text, TestVerticals.Travel.PreFilterPhrases).ShouldBeFalse();
        ExtractionPreFilter.IsWorthExtracting(text, []).ShouldBeTrue("only the pack's phrases skip it");
    }

    [Theory]
    [InlineData("What's my booking status? Also, I love quiet beaches.")]
    [InlineData("I want a hotel with a free refund policy and a kids' club.")]
    [InlineData("This summer: me, my husband and two kids aged 5 and 8.")]
    [InlineData("Is the room refundable?")]
    public void Travel_texts_with_a_statement_still_reach_the_model(string text) =>
        ExtractionPreFilter.IsWorthExtracting(text, TestVerticals.Travel.PreFilterPhrases).ShouldBeTrue();

    [Fact]
    public void The_travel_pack_maps_booking_events()
    {
        var aliases = TestVerticals.Travel.EventKindAliases;

        aliases["BOOKING"].ShouldBe(SignalKind.Order);
        aliases["order_checkout"].ShouldBe(SignalKind.Order, "aliases ignore case");
        aliases["CONFIRM"].ShouldBe(SignalKind.Checkout);
        TestVerticals.Retail.EventKindAliases.ShouldBeEmpty();
    }

    private static readonly Regex OldOrderStatusPattern = new(
        @"\b(where('?s| is) my (order|parcel|package|delivery)|order (status|number|#)|track(ing)? (my )?(order|parcel|package|number)|when will (my|it|the order) (arrive|ship|be delivered)|has my order (shipped|been sent)|refund status|cancel my order|return (label|status))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
}
