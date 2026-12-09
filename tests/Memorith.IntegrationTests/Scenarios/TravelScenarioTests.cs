using System.Text.Json;
using Memorith.Api.Recommendations;
using Memorith.Core.Ai;
using Memorith.Core.Memory;
using Memorith.Core.Verticals;
using Memorith.IntegrationTests.Persistence;
using Shouldly;

namespace Memorith.IntegrationTests.Scenarios;

/// <summary>
/// The demo's story on the travel tenant configuration (T4d.4): Anna's beach views (act 1), then acts 2 → 4 → 5 from
/// <c>samples/verticals/travel/personas/anna-dxb.json</c>, played through the assistant endpoint against the synthetic
/// travel fixture with <c>samples/verticals/travel/appsettings.travel.json</c>. After each act it checks the facts, the
/// ranking and its explanation, and the <c>memory*</c> traits the CDP sink receives. Act 5 is played on her phone after
/// she logs in on both devices (the identity merge, T4.5), then "forget this". The same infrastructure runs a retail
/// persona when the settings file selects the retail pack.
/// </summary>
/// <remarks>
/// Embeddings are the deterministic fake (random per text), so their similarity adds only a few hundredths to a score:
/// the assertions rely on the fact rules' margins, and leave the order of items that only noise separates open.
/// </remarks>
[Collection(SerialCollection.Name)]
public sealed class TravelScenarioTests(PostgresFixture postgres)
{
    [Fact]
    public async Task Anna_from_DXB_acts_2_4_and_5()
    {
        await using var host = await ScenarioTestHost.StartAsync(postgres, Path.Combine("travel", "appsettings.travel.json"));
        var anna = Persona.Load("travel", "anna-dxb");

        // Act 1: anonymous, she browses beach destinations (both labelled Beach), which gives her a Beach affinity.
        await host.ViewAsync(anna, "dst-bali", "dst-maldives", "dst-bali", "dst-maldives", "dst-bali", "dst-maldives");

        // Act 2: family of four, vegetarian husband, Bali last year, short layovers, summer.
        await host.PlayAsync(anna, anna.Act(2));

        var facts = Active(await host.FactsAsync(anna.GuestRef));
        facts.Select(f => (f.Subject, f.Predicate, Value(f), f.About)).ShouldBe(
            [
                ("travel_party", "is", "family 2+2", FactAbout.Self),
                ("diet", "is", "vegetarian", FactAbout.Companion),
                ("destination", "visited", "bali 2025", FactAbout.Self),
                ("max_layover", "is", "2 hours", FactAbout.Self),
                ("travel_season", "plans", "summer", FactAbout.Self),
            ],
            ignoreOrder: true);
        facts.Single(f => f.Subject == "diet").AboutRelation.ShouldBe("husband");
        (await host.AuditsAsync(anna.GuestRef)).ShouldAllBe(a => a.Actor == "fake-extraction/extraction.v3+travel.v1");

        var home = await host.RecommendAsync(anna, "home-destinations");
        home.Source.ShouldBe("computed");
        home.Items.ShouldAllBe(i => i.Kind == "destination");
        Skus(home).ShouldNotContain("dst-bali", "visited last year");
        Skus(home).ShouldNotContain("dst-kyoto", "no direct flight from DXB");
        Skus(home).ShouldNotContain("dst-santorini", "no direct flight from DXB");
        Skus(home).Take(3).ShouldBe(
            ["dst-lisbon", "dst-tbilisi", "dst-zanzibar"],
            ignoreOrder: true,
            "family-friendly, best in summer, direct: what she said outranks act 1's beach views (Phuket is a family beach, but not in summer)");
        Explanation(home.Items[0]).ShouldBe(("reason.family", "Great for families with kids"));

        var hotels = await host.RecommendAsync(anna, "destination-hotels", context: "dst-zanzibar");
        Skus(hotels).ShouldBe(["htl-zanzibar-family", "htl-zanzibar-value"], "kids club and vegetarian first; adults-only is excluded");
        Explanation(hotels.Items[0]).ShouldBe(("reason.family", "Great for families with kids"));

        var afterAct2 = (await host.TraitWritesAsync(anna.GuestRef)).Last();
        afterAct2.Target.BrowserId.ShouldBe(anna.GuestRef);
        Traits(afterAct2).OrderBy(t => t.Key, StringComparer.Ordinal).ShouldBe(
            [
                new("memoryDiet", "vegetarian"),
                new("memoryMaxLayover", "2 hours"),
                new("memorySeason", "summer"),
                new("memoryTravelParty", "family"),
            ]);
        afterAct2.Traits.ShouldContainKey("memoryLastMemoryUpdate");

        // Act 4: the kids stay with grandma; just the two of them, for their anniversary.
        await host.PlayAsync(anna, anna.Act(4));

        var all = await host.FactsAsync(anna.GuestRef);
        var family = all.Single(f => f.Subject == "travel_party" && Value(f) == "family 2+2");
        var couple = all.Single(f => f.Subject == "travel_party" && Value(f) == "couple");
        family.Status.ShouldBe(FactStatus.Superseded, "travel_party is single-valued: the new value replaces the old one");
        family.SupersededBy.ShouldBe(couple.Id);
        couple.Status.ShouldBe(FactStatus.Active);
        Active(all).Select(f => f.Subject).ShouldBe(["diet", "destination", "max_layover", "travel_season", "travel_party", "occasion"], ignoreOrder: true);

        hotels = await host.RecommendAsync(anna, "destination-hotels", context: "dst-zanzibar");
        hotels.Source.ShouldBe("computed", "the changed facts change the profile hash, so the cached list is not reused");
        Skus(hotels).ShouldBe(["htl-zanzibar-adults", "htl-zanzibar-family", "htl-zanzibar-value"]);
        Explanation(hotels.Items[0]).ShouldBe(("reason.romantic", "Romantic, adults only"));

        home = await host.RecommendAsync(anna, "home-destinations");
        home.Items[0].Sku.ShouldBe("dst-zanzibar", "romantic and best in summer, with a direct flight");
        Explanation(home.Items[0]).Key.ShouldBe("reason.romantic");
        Skus(home).ShouldNotContain("dst-bali");

        var afterAct4 = (await host.TraitWritesAsync(anna.GuestRef)).Last();
        Traits(afterAct4)["memoryTravelParty"].ShouldBe("couple");
        Traits(afterAct4)["memoryOccasion"].ShouldBe("anniversary");
        Traits(afterAct4)["memoryDiet"].ShouldBe("vegetarian");

        // Before she leaves the laptop, she logs in (the demo login: email only).
        var laptop = (await host.GuestIdAsync(anna.GuestRef)).ShouldNotBeNull();
        (await host.LoginAsync(anna)).ShouldBe(laptop, "a new identity is linked; nothing to merge");

        // Act 5, on her phone: an anonymous visitor at first, who knows nothing about her.
        var phone = anna.OnSecondDevice();
        await host.ViewAsync(phone, "dst-zanzibar", "dst-zanzibar");
        var phoneGuest = (await host.GuestIdAsync(phone.GuestRef)).ShouldNotBeNull();
        phoneGuest.ShouldNotBe(laptop);
        (await host.FactsAsync(phone.GuestRef)).ShouldBeEmpty();

        // She logs in on the phone: the email is the laptop guest's, so the phone's visitor merges into it (T4.5).
        (await host.LoginAsync(phone)).ShouldBe(laptop);
        (await host.GuestIdAsync(phone.GuestRef)).ShouldBe(laptop, "the phone's browser id now resolves to her");
        Active(await host.FactsAsync(phone.GuestRef)).Select(f => f.Subject).ShouldBe(
            ["diet", "destination", "max_layover", "travel_season", "travel_party", "occasion"], ignoreOrder: true, "her memory is there");
        hotels = await host.RecommendAsync(phone, "destination-hotels", context: "dst-zanzibar");
        hotels.Items[0].Sku.ShouldBe("htl-zanzibar-adults", "the phone gets her ranking, not an anonymous one");

        // Act 5, still on the phone: "forget that my husband is vegetarian".
        await host.PlayAsync(phone, anna.Act(5));

        all = await host.FactsAsync(anna.GuestRef);
        all.Single(f => f.Subject == "diet").Status.ShouldBe(FactStatus.Erased);
        Active(all).ShouldNotContain(f => f.Subject == "diet");

        hotels = await host.RecommendAsync(anna, "destination-hotels", context: "dst-zanzibar");
        hotels.Items[0].Sku.ShouldBe("htl-zanzibar-adults");
        Explanation(hotels.Items[0]).ShouldBe(("reason.romantic", "Romantic, adults only"));

        var afterAct5 = (await host.TraitWritesAsync(anna.GuestRef)).Last();
        afterAct5.Target.BrowserId.ShouldBe(phone.GuestRef, "the traits go to the browser id she uses now");
        afterAct5.Traits.ShouldNotContainKey("memoryDiet");
        afterAct5.RemovedKeys.ShouldBe(["memoryDiet"], "CDP gets the key cleared, not left behind");
        Traits(afterAct5)["memoryTravelParty"].ShouldBe("couple");
        var state = (await host.CdpStateAsync(anna.GuestRef)).ShouldNotBeNull();
        JsonDocument.Parse(state.Traits).RootElement.TryGetProperty("memoryDiet", out _).ShouldBeFalse();

        // One Extraction call per turn, one Assistant call per turn, and no model on the read path.
        host.WorkersAi.Chat(AiRole.Extraction).Requests.Count.ShouldBe(3);
        host.WorkersAi.Chat(AiRole.Consolidation).Requests.ShouldBeEmpty();
        host.Api.Ai.Chat(AiRole.Assistant).Requests.Count.ShouldBe(3);
        host.Api.Ai.Chat(AiRole.Rerank).Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_same_infrastructure_runs_a_retail_persona()
    {
        await using var host = await ScenarioTestHost.StartAsync(postgres, Path.Combine("retail", "appsettings.retail.json"));
        var layla = Persona.Load("retail", "layla");

        await host.PlayAsync(layla, layla.Act(1));

        Active(await host.FactsAsync(layla.GuestRef)).Select(f => (f.Subject, f.Predicate, Value(f))).ShouldBe(
            [("brand", "prefers", "maison fictive"), ("category", "avoids", "incense")], ignoreOrder: true);
        (await host.AuditsAsync(layla.GuestRef)).ShouldAllBe(a => a.Actor == "fake-extraction/extraction.v3+retail.v1");

        var home = await host.RecommendAsync(layla, "home");
        home.Source.ShouldBe("computed");
        Skus(home).ShouldNotContain("SYN-0003", "she avoids incense");
        Skus(home).ShouldNotContain("SYN-0007", "inactive in the feed");
        home.Items[0].Sku.ShouldBeOneOf(["SYN-0001", "SYN-0002", "SYN-0005", "SYN-0009"], "a Maison Fictive product first");
        Explanation(home.Items[0]).ShouldBe(("reason.preference", "Because you prefer Maison Fictive"), "the stated preference, not a behaviour affinity");

        (await host.TraitWritesAsync(layla.GuestRef)).ShouldBeEmpty("the retail sample names no CDP sink, and its pack maps no traits");
        host.Api.Ai.Chat(AiRole.Rerank).Requests.ShouldBeEmpty();
    }

    private static List<MemoryFact> Active(IEnumerable<MemoryFact> facts) => [.. facts.Where(f => f.Status == FactStatus.Active)];

    private static string Value(MemoryFact fact) => JsonSerializer.Deserialize<string>(fact.Value)!;

    private static List<string> Skus(RecommendationsResponse response) => [.. response.Items.Select(i => i.Sku)];

    private static (string Key, string Text) Explanation(RecommendationItemResponse item) => (item.Explanation.Key, item.Explanation.Text);

    /// <summary>The written traits without the update time, which moves on every change.</summary>
    private static Dictionary<string, string> Traits(Memorith.Core.Cdp.CdpTraitWrite write) =>
        write.Traits.Where(t => t.Key != "memoryLastMemoryUpdate").ToDictionary(t => t.Key, t => t.Value?.ToString() ?? string.Empty);
}
