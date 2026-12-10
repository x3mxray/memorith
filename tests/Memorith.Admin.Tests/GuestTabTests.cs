using Bunit;
using Memorith.Admin.Components.Guests.Tabs;
using Memorith.Admin.Guests;
using Memorith.Core.Recommendations;
using Memorith.Core.Verticals;
using Shouldly;
using static Memorith.Admin.Tests.GuestFixtures;

namespace Memorith.Admin.Tests;

/// <summary>bUnit tests of the guest explorer's header and tabs (T3b.3), with masking (T3b.2).</summary>
public sealed class GuestTabTests : BunitContext
{
    [Fact]
    public void Header_masks_identifiers_for_a_viewer()
    {
        var summary = Summary(new IdentityRow("browser_id", "5f0c7a2e-1d4e-4b7a-9c1d-0e2f3a4b5c9b", At));

        var cut = Render<GuestHeader>(p => p
            .Add(c => c.Summary, summary)
            .Add(c => c.TenantName, "skywings")
            .Add(c => c.Mask, PiiMasker.Masking));

        cut.Find("td.identifier").TextContent.ShouldBe("5f0c…9b");
        cut.Markup.ShouldNotContain("5f0c7a2e-1d4e");
        cut.Markup.ShouldContain("masked for your role");
        cut.Find("table.consents").TextContent.ShouldContain("personalization");
    }

    [Fact]
    public void Header_shows_identifiers_to_an_editor()
    {
        var summary = Summary(new IdentityRow("browser_id", "5f0c7a2e-1d4e-4b7a-9c1d-0e2f3a4b5c9b", At));

        var cut = Render<GuestHeader>(p => p
            .Add(c => c.Summary, summary)
            .Add(c => c.TenantName, "skywings")
            .Add(c => c.Mask, PiiMasker.None));

        cut.Find("td.identifier").TextContent.ShouldBe("5f0c7a2e-1d4e-4b7a-9c1d-0e2f3a4b5c9b");
        cut.Markup.ShouldNotContain("masked for your role");
    }

    [Fact]
    public void Active_facts_list_each_fact_with_about_and_masked_text()
    {
        var facts = new[]
        {
            Fact(),
            Fact(subject: "diet", value: "vegetarian", text: "My husband is vegetarian, call 0044 7700 900123", about: "companion", aboutRelation: "husband"),
        };

        var cut = Render<FactsTab>(p => p.Add(c => c.Facts, facts).Add(c => c.Mask, PiiMasker.Masking).Add(c => c.CanEdit, false));

        var rows = cut.FindAll("table.facts tbody tr");
        rows.Count.ShouldBe(2);
        rows[0].TextContent.ShouldContain("aisle");
        rows[1].TextContent.ShouldContain("companion (husband)");
        rows[1].TextContent.ShouldContain(PiiMasker.MaskedPhone);
        rows[1].TextContent.ShouldNotContain("7700");
        cut.FindAll("button[name=DeleteFactId]").ShouldBeEmpty();
    }

    [Fact]
    public void Active_facts_offer_delete_only_to_an_editor()
    {
        var fact = Fact();

        var cut = Render<FactsTab>(p => p.Add(c => c.Facts, [fact]).Add(c => c.Mask, PiiMasker.None).Add(c => c.CanEdit, true));

        cut.Find("button[name=DeleteFactId]").GetAttribute("value").ShouldBe(fact.Id.ToString());
    }

    [Fact]
    public void Active_facts_say_when_there_are_none()
    {
        var cut = Render<FactsTab>(p => p.Add(c => c.Facts, []).Add(c => c.Mask, PiiMasker.Masking));

        cut.Markup.ShouldContain("No active facts.");
    }

    [Fact]
    public void Timeline_lists_past_facts_and_the_audit_history()
    {
        var superseded = Fact(value: "window", status: "superseded");
        var timeline = new TimelineView(
            [superseded],
            [
                new AuditRow(At.AddDays(1), "update", "gpt-5-mini/extraction.v3+travel.v1", superseded.Id, "seat", "prefers", 2),
                new AuditRow(At, "add", "admin/jane", superseded.Id, "seat", "prefers", 0),
            ]);

        var cut = Render<TimelineTab>(p => p.Add(c => c.Timeline, timeline).Add(c => c.Mask, PiiMasker.Masking));

        cut.Find("table.past-facts tbody tr").TextContent.ShouldContain("superseded");
        var audit = cut.FindAll("table.audit tbody tr");
        audit.Count.ShouldBe(2);
        audit[0].TextContent.ShouldContain("gpt-5-mini/extraction.v3+travel.v1");
        audit[1].TextContent.ShouldContain("admin/jane");
    }

    [Fact]
    public void Provenance_shows_deciders_and_masked_signal_text()
    {
        var fact = Fact();
        var rows = new[]
        {
            new ProvenanceRow(fact, ["gpt-5-mini/extraction.v3"], [new SignalRow(Guid.NewGuid(), "chat", "assistant", At, "I always pick the aisle, mail me at jane@example.com")]),
            new ProvenanceRow(Fact(subject: "budget"), ["admin/jane"], []),
        };

        var cut = Render<ProvenanceTab>(p => p.Add(c => c.Rows, rows).Add(c => c.Mask, PiiMasker.Masking));

        var articles = cut.FindAll("article.provenance");
        articles.Count.ShouldBe(2);
        articles[0].TextContent.ShouldContain("gpt-5-mini/extraction.v3");
        articles[0].QuerySelector("table.signals")!.TextContent.ShouldContain("[email]");
        articles[0].TextContent.ShouldNotContain("jane@example.com");
        articles[1].TextContent.ShouldContain("No evidence signals");
    }

    [Fact]
    public void Aggregates_list_scores_by_dimension()
    {
        var rows = new[] { new AggregateRow("category", "beach", 4.5, At), new AggregateRow("product", "DEST-BALI", 2, At) };

        var cut = Render<AggregatesTab>(p => p.Add(c => c.Rows, rows));

        var cells = cut.FindAll("table.aggregates tbody tr");
        cells.Count.ShouldBe(2);
        cells[0].TextContent.ShouldContain("beach");
        cells[0].TextContent.ShouldContain("4.5");
    }

    [Fact]
    public void Profile_shows_filters_fired_rules_and_affinities()
    {
        var factId = Guid.NewGuid();
        var profile = new GuestProfile
        {
            GuestId = Guid.NewGuid(),
            ProfileHash = "abc123",
            Filters = new ProfileFilters
            {
                Exclusions = [new Exclusion("category", "ski", factId)],
                Budget = new Budget(null, 2000m, "EUR"),
                Rules =
                [
                    new ProfileRule(
                        "family-friendly",
                        [new ProfileRuleEffect(FactRuleEffectType.Boost, "familyFriendly", "true", AttributeComparison.Equal, 0.3, ["hotel"])],
                        "rule",
                        "family-friendly hotels",
                        "kids",
                        [factId]),
                ],
            },
            TopAffinities = [new Affinity("category", "beach", 0.8, AffinityOrigin.Fact)],
        };

        var cut = Render<ProfileTab>(p => p.Add(c => c.Profile, new ProfileView(profile, "text-embedding-3-small", null, At)));

        cut.Markup.ShouldContain("up to 2000 EUR");
        cut.Find("table.exclusions").TextContent.ShouldContain("ski");
        var rule = cut.Find("tr[data-rule-id=family-friendly]");
        rule.TextContent.ShouldContain("family-friendly hotels");
        rule.TextContent.ShouldContain("boost: familyFriendly equal true ×0.3 [hotel]");
        cut.Find("table.affinities").TextContent.ShouldContain("beach");
    }

    [Fact]
    public void Profile_says_when_none_was_built()
    {
        var cut = Render<ProfileTab>(p => p.Add(c => c.Profile, (ProfileView?)null));

        cut.Markup.ShouldContain("No profile yet");
    }

    [Fact]
    public void Cdp_traits_show_the_last_snapshot_and_the_sync_state()
    {
        var cdp = new CdpView(
            "failed", At, "event",
            [KeyValuePair.Create("memoryTravelParty", "family"), KeyValuePair.Create("memoryDiet", "vegetarian")],
            2, "CDP returned 503", At.AddMinutes(5));

        var cut = Render<CdpTab>(p => p.Add(c => c.Cdp, cdp).Add(c => c.Mask, PiiMasker.Masking));

        cut.FindAll("table.traits tbody tr").Count.ShouldBe(2);
        cut.Markup.ShouldContain("memoryTravelParty");
        cut.Find("dd.error").TextContent.ShouldBe("CDP returned 503");
    }

    [Fact]
    public void Cdp_traits_say_when_the_guest_was_never_synced()
    {
        var cut = Render<CdpTab>(p => p.Add(c => c.Cdp, (CdpView?)null).Add(c => c.Mask, PiiMasker.Masking));

        cut.Markup.ShouldContain("Never synced to CDP");
    }
}
