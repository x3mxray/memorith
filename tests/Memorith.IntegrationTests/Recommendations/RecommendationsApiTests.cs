using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Memorith.Api.Recommendations;
using Memorith.Core.Access;
using Memorith.Core.Ai;
using Memorith.Core.RecommendationData;
using Memorith.Core.Recommendations;
using Memorith.IntegrationTests.Api;
using Memorith.IntegrationTests.Persistence;
using Shouldly;

namespace Memorith.IntegrationTests.Recommendations;

/// <summary>One API host for the class; each test uses its own tenants. Rerank is switched on for <c>pdp</c> to prove the read path never uses it.</summary>
public sealed class RecommendationsApiFixture(PostgresFixture postgres) : IAsyncLifetime
{
    public ApiTestHost Host { get; private set; } = null!;

    internal RecoServingData Data { get; private set; } = null!;

    public PostgresFixture Postgres => postgres;

    public async ValueTask InitializeAsync()
    {
        Host = await ApiTestHost.StartAsync(postgres, new Dictionary<string, string?>
        {
            ["Recommendations:Slots:pdp:Rerank:Enabled"] = "true",
            ["Cache:Postgres:CleanupEnabled"] = "false",

            // Kind-scoped travel slots (T3c.4), as in samples/verticals/travel/appsettings.travel.json.
            ["Recommendations:Slots:home-destinations:Kinds:0"] = "destination",
            ["Recommendations:Slots:destination-hotels:Kinds:0"] = "hotel",
            ["Recommendations:Slots:destination-hotels:ContextRelation"] = "destinationId",

            // Few vector candidates, so a related hotel far from the profile can only come from the related provider.
            ["Recommendations:Slots:destination-hotels:Candidates:Vector"] = "2",
        });
        Data = new RecoServingData(Host.Services, Host.ConnectionString);
    }

    public async ValueTask DisposeAsync() => await Host.DisposeAsync();
}

/// <summary>
/// <c>GET /v1/recommendations/{guestRef}</c> end to end (T3.5): the real API host on Postgres (session cache L2 in
/// <c>cache_entry</c>), the TestKit AI fakes (no model is ever called).
/// </summary>
[Collection(SerialCollection.Name)]
public sealed class RecommendationsApiTests(RecommendationsApiFixture fixture) : IClassFixture<RecommendationsApiFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private ApiTestHost Host => fixture.Host;

    private RecoServingData Data => fixture.Data;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_miss_is_computed_and_cached_and_the_next_request_is_a_hit()
    {
        var (tenantId, client) = await TenantAsync("miss-hit");
        await CatalogAsync(tenantId);
        var guestId = await Data.GuestAsync(tenantId, "b-1");
        var hash = await Data.ProfileAsync(tenantId, guestId, RecoServingData.Vec((0, 1)));

        var first = await GetAsync(client, "/v1/recommendations/b-1?limit=3");
        first.Source.ShouldBe("computed");
        first.Slot.ShouldBe("home");
        first.Degraded.ShouldBeFalse();
        first.Items.Select(i => i.Sku).ShouldBe(["A", "B", "C"]);
        var top = first.Items[0];
        top.Rank.ShouldBe(1);
        top.Name.ShouldBe("Product A");
        top.Url.ShouldBe("https://shop.example/p/A");
        top.Image.ShouldBe("https://shop.example/img/A.jpg");
        top.Price.ShouldBe(50m);
        top.Currency.ShouldBe("EUR");
        top.Score.ShouldBeGreaterThan(first.Items[1].Score);
        top.Explanation.Key.ShouldBe(ExplanationTemplates.Similar);
        top.Explanation.Text.ShouldBe("Matches your taste");

        (await WaitForKeysAsync(tenantId, guestId, 1)).ShouldBe([Memorith.Infrastructure.Recommendations.RecommendationSessionCache.Key(tenantId, guestId, "home", hash)]);

        var second = await GetAsync(client, "/v1/recommendations/b-1?limit=3");
        second.Source.ShouldBe("cache");
        second.Items.Select(i => i.Sku).ShouldBe(["A", "B", "C"]);
        second.Items.Select(i => i.Score).ShouldBe(first.Items.Select(i => i.Score));
        NoChatCalls();
    }

    [Fact]
    public async Task A_product_that_goes_out_of_stock_is_dropped_from_the_cached_list_and_prices_are_current()
    {
        var (tenantId, client) = await TenantAsync("stock");
        await CatalogAsync(tenantId);
        var guestId = await Data.GuestAsync(tenantId, "b-1");
        await Data.ProfileAsync(tenantId, guestId, RecoServingData.Vec((0, 1)));
        (await GetAsync(client, "/v1/recommendations/b-1?limit=3")).Items.Select(i => i.Sku).ShouldBe(["A", "B", "C"]);

        await Data.ExecuteAsync("UPDATE product SET in_stock = false WHERE tenant_id = $1 AND sku = 'A'", tenantId);
        await Data.ExecuteAsync("UPDATE product SET sale_price = 39.90 WHERE tenant_id = $1 AND sku = 'B'", tenantId);
        await Data.ExecuteAsync("UPDATE product SET is_active = false WHERE tenant_id = $1 AND sku = 'C'", tenantId);

        var after = await GetAsync(client, "/v1/recommendations/b-1?limit=3");
        after.Source.ShouldBe("cache");
        after.Items.Select(i => i.Sku).ShouldBe(["B", "D", "E"]);
        after.Items[0].SalePrice.ShouldBe(39.90m);
    }

    [Fact]
    public async Task Context_neighbours_are_blended_in_and_the_context_product_is_never_returned()
    {
        var (tenantId, client) = await TenantAsync("context");
        await CatalogAsync(tenantId);
        // X is far from the profile (no vector match) but often bought with A.
        await Data.ProductAsync(tenantId, "X", RecoServingData.Vec((7, 1)), name: "Laces");
        await Data.CoPurchaseAsync(tenantId, "A", "X", 1.0);
        var guestId = await Data.GuestAsync(tenantId, "b-1");
        await Data.ProfileAsync(tenantId, guestId, RecoServingData.Vec((0, 1)));

        var plain = await GetAsync(client, "/v1/recommendations/b-1?slot=pdp&limit=3");
        plain.Items.Select(i => i.Sku).ShouldNotContain("X");

        var withContext = await GetAsync(client, "/v1/recommendations/b-1?slot=pdp&limit=3&context=A");
        withContext.Source.ShouldBe("cache", "context is blended into the cached slot list, not part of its key");
        withContext.Items.Select(i => i.Sku).ShouldNotContain("A");
        var laces = withContext.Items.Where(i => i.Sku == "X").ShouldHaveSingleItem();
        laces.Rank.ShouldBe(1);
        laces.Explanation.Key.ShouldBe(ExplanationTemplates.BoughtTogether);
        laces.Explanation.Args.ShouldBe(new Dictionary<string, string> { ["product"] = "Product A" });
        laces.Explanation.Text.ShouldBe("Often bought together with Product A");
        NoChatCalls();
    }

    [Fact]
    public async Task An_unknown_guest_gets_popular_items_and_is_not_created()
    {
        var (tenantId, client) = await TenantAsync("unknown");
        await CatalogAsync(tenantId);
        await Data.ProductAsync(tenantId, "SHOE", categories: ["Shoes"]);
        await Data.ProductAsync(tenantId, "SOCK", categories: ["Shoes"]);
        await Data.PopularAsync(tenantId, PopularScope.Global, ("C", 30), ("D", 20), ("A", 10));
        await Data.PopularAsync(tenantId, PopularScope.ForCategory("Shoes"), ("SOCK", 8), ("SHOE", 4));
        var guests = await Data.GuestCountAsync(tenantId);

        var global = await GetAsync(client, "/v1/recommendations/nobody?limit=5");
        global.Source.ShouldBe("popular");
        global.Items.Select(i => i.Sku).ShouldBe(["C", "D", "A"]);
        global.Items[0].Score.ShouldBe(1.0);
        global.Items[0].Explanation.Key.ShouldBe(ExplanationTemplates.Popular);

        // On a PDP: the context product's category, without the context product itself.
        var category = await GetAsync(client, "/v1/recommendations/nobody?slot=pdp&context=SHOE");
        category.Source.ShouldBe("popular");
        category.Items.Select(i => i.Sku).ShouldBe(["SOCK"]);

        // A known guest without a profile yet gets the same.
        await Data.GuestAsync(tenantId, "new-guest");
        (await GetAsync(client, "/v1/recommendations/new-guest?limit=5")).Items.Select(i => i.Sku).ShouldBe(["C", "D", "A"]);

        (await Data.GuestCountAsync(tenantId)).ShouldBe(guests + 1, "only the seeded guest exists; unknown references are never created");
        NoChatCalls();
    }

    [Fact]
    public async Task Tenants_never_see_each_others_products_or_cached_lists()
    {
        var (tenantA, clientA) = await TenantAsync("iso-a");
        var (tenantB, clientB) = await TenantAsync("iso-b");
        await CatalogAsync(tenantA);
        await Data.ProductAsync(tenantB, "A", RecoServingData.Vec((0, 1)), name: "B's own A");
        await Data.PopularAsync(tenantB, PopularScope.Global, ("A", 1));
        var guestA = await Data.GuestAsync(tenantA, "same-ref");
        await Data.ProfileAsync(tenantA, guestA, RecoServingData.Vec((0, 1)));
        await Data.GuestAsync(tenantB, "same-ref");

        var a = await GetAsync(clientA, "/v1/recommendations/same-ref?limit=5");
        a.Source.ShouldBe("computed");
        a.Items.Select(i => i.Name).ShouldNotContain("B's own A");

        var b = await GetAsync(clientB, "/v1/recommendations/same-ref?limit=5");
        b.Source.ShouldBe("popular", "tenant B's guest has no profile; tenant A's cached list is not B's");
        b.Items.Select(i => (i.Sku, i.Name)).ShouldBe([("A", "B's own A")]);
    }

    [Fact]
    public async Task A_key_without_the_recommendations_scope_is_forbidden_and_no_key_is_unauthorized()
    {
        var (_, key) = await Host.CreateTenantWithKeyAsync("scope", ApiScopes.MemoryRead, ApiScopes.EventsWrite);
        using var forbidden = await Host.ClientWithKey(key).GetAsync("/v1/recommendations/b-1", Ct);
        forbidden.StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        using var anonymous = await Host.ClientWithKey(null).GetAsync("/v1/recommendations/b-1", Ct);
        anonymous.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Invalid_parameters_are_400()
    {
        var (_, client) = await TenantAsync("invalid");
        foreach (var query in new[] { "limit=0", "limit=51", "slot=Bad%20Slot", "guestRefKind=loyaltyCard", "context=%20" })
        {
            using var response = await client.GetAsync($"/v1/recommendations/b-1?{query}", Ct);
            response.StatusCode.ShouldBe(HttpStatusCode.BadRequest, query);
        }
    }

    [Fact]
    public async Task The_contract_is_in_the_OpenAPI_document()
    {
        var document = await Host.ClientWithKey(null).GetStringAsync("/openapi/v1.json", Ct);
        document.ShouldContain("/v1/recommendations/{guestRef}");
        document.ShouldContain("RecommendationsResponse");
        document.ShouldContain("RecommendationExplanationResponse");
    }

    [Fact]
    public async Task Cold_misses_and_hits_are_fast()
    {
        var (tenantId, client) = await TenantAsync("latency");
        for (var i = 0; i < 200; i++)
        {
            await Data.ProductAsync(tenantId, $"L{i:000}", RecoServingData.Vec((i % 64, 1), ((i * 7 + 3) % 64, 0.5f)), categories: [$"cat{i % 5}"]);
        }

        await Data.PopularAsync(tenantId, PopularScope.Global, [.. Enumerable.Range(0, 50).Select(i => ($"L{i:000}", 50.0 - i))]);
        const int guests = 30;
        for (var g = 0; g < guests; g++)
        {
            var guestId = await Data.GuestAsync(tenantId, $"lat-{g}");
            await Data.ProfileAsync(
                tenantId, guestId, RecoServingData.Vec((g % 64, 1)),
                [new Affinity(ProductFields.Category, $"cat{g % 5}", 0.8)],
                new ProfileFilters { AlreadyBought = [$"L{g:000}"] });
        }

        await GetAsync(client, "/v1/recommendations/lat-0"); // JIT and pools warm; not measured
        var cold = new List<double>();
        var warm = new List<double>();
        for (var g = 1; g < guests; g++)
        {
            var watch = Stopwatch.StartNew();
            (await GetAsync(client, $"/v1/recommendations/lat-{g}?context=L100")).Source.ShouldBe("computed");
            cold.Add(watch.Elapsed.TotalMilliseconds);
            watch.Restart();
            (await GetAsync(client, $"/v1/recommendations/lat-{g}?context=L100")).Source.ShouldBe("cache");
            warm.Add(watch.Elapsed.TotalMilliseconds);
        }

        var report = $"cold miss p50 {P(cold, 0.5):0.0} ms, p95 {P(cold, 0.95):0.0} ms; hit p50 {P(warm, 0.5):0.0} ms, p95 {P(warm, 0.95):0.0} ms (200 products, in-process host, Testcontainers Postgres)";
        TestContext.Current.TestOutputHelper?.WriteLine(report);
        P(cold, 0.95).ShouldBeLessThan(1000, report); // A sanity bound; the 150 ms target is measured under load in T3.7.
        NoChatCalls();
    }

    [Fact]
    public async Task An_inline_run_over_its_time_budget_falls_back_to_popular_items_and_is_not_cached()
    {
        await using var host = await ApiTestHost.StartAsync(fixture.Postgres, new Dictionary<string, string?>
        {
            ["Recommendation:Session:InlineTimeout"] = "00:00:00.001",
        });
        var data = new RecoServingData(host.Services, host.ConnectionString);
        var (tenantId, key) = await host.CreateTenantWithKeyAsync("slow", ApiScopes.RecommendationsRead);
        using var client = host.ClientWithKey(key);
        await data.ProductAsync(tenantId, "A", RecoServingData.Vec((0, 1)));
        await data.ProductAsync(tenantId, "P", RecoServingData.Vec((5, 1)));
        await data.PopularAsync(tenantId, PopularScope.Global, ("P", 3));
        var guestId = await data.GuestAsync(tenantId, "b-1");
        await data.ProfileAsync(tenantId, guestId, RecoServingData.Vec((0, 1)));

        var response = await GetAsync(client, "/v1/recommendations/b-1");

        response.Source.ShouldBe("popular");
        response.Degraded.ShouldBeTrue();
        response.Items.Select(i => i.Sku).ShouldBe(["P"]);
        (await data.CacheKeysOfAsync(tenantId, guestId)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_kind_scoped_slot_returns_only_its_kind_and_a_related_slot_only_the_context_items_relatives()
    {
        var (tenantId, client) = await TenantAsync("kinds");
        await TravelCatalogAsync(tenantId);
        var guestId = await Data.GuestAsync(tenantId, "anna");
        var hash = await Data.ProfileAsync(tenantId, guestId, RecoServingData.Vec((0, 1)));

        var destinations = await GetAsync(client, "/v1/recommendations/anna?slot=home-destinations&limit=10");
        destinations.Source.ShouldBe("computed");
        destinations.Items.Select(i => i.Sku).ShouldBe(["dst-a", "dst-b"]);
        destinations.Items.ShouldAllBe(i => i.Kind == "destination" && i.ItemId == i.Sku);

        var hotelsOfA = await GetAsync(client, "/v1/recommendations/anna?slot=destination-hotels&context=dst-a&limit=10");
        hotelsOfA.Items.Select(i => i.Sku).ShouldBe(["htl-a1", "htl-a2", "htl-a3"], ignoreOrder: true);
        hotelsOfA.Items.ShouldAllBe(i => i.Kind == "hotel");

        // htl-b1 is far from the profile, so only the related provider brings it in.
        var hotelsOfB = await GetAsync(client, "/v1/recommendations/anna?slot=destination-hotels&context=dst-b&limit=10");
        hotelsOfB.Items.Select(i => i.Sku).ShouldBe(["htl-b1"]);

        // Each context item has its own cached list; a repeat is a hit.
        (await GetAsync(client, "/v1/recommendations/anna?slot=destination-hotels&context=dst-a&limit=10")).Source.ShouldBe("cache");
        var keys = await WaitForKeysAsync(tenantId, guestId, 3);
        keys.ShouldContain(Memorith.Infrastructure.Recommendations.RecommendationSessionCache.Key(tenantId, guestId, "destination-hotels", hash, "dst-a"));
        keys.ShouldContain(Memorith.Infrastructure.Recommendations.RecommendationSessionCache.Key(tenantId, guestId, "destination-hotels", hash, "dst-b"));

        // A slot without kinds still serves every kind (retail behaviour).
        (await GetAsync(client, "/v1/recommendations/anna?limit=20")).Items.Select(i => i.Kind).Distinct().ShouldBe(["destination", "hotel"], ignoreOrder: true);
        NoChatCalls();
    }

    [Fact]
    public async Task A_visitor_without_a_profile_gets_the_context_items_relatives()
    {
        var (tenantId, client) = await TenantAsync("kinds-anon");
        await TravelCatalogAsync(tenantId);
        await Data.PopularAsync(tenantId, PopularScope.Global, ("dst-b", 9), ("htl-b1", 8), ("htl-a2", 5));

        var hotels = await GetAsync(client, "/v1/recommendations/nobody?slot=destination-hotels&context=dst-a&limit=10");

        hotels.Source.ShouldBe("popular");
        hotels.Items[0].Sku.ShouldBe("htl-a2", "the popular one first");
        hotels.Items.Select(i => i.Sku).ShouldBe(["htl-a2", "htl-a1", "htl-a3"]);

        var destinations = await GetAsync(client, "/v1/recommendations/nobody?slot=home-destinations");
        destinations.Items.Select(i => i.Sku).ShouldBe(["dst-b"]);
    }

    /// <summary>Two destinations and their hotels: dst-a's hotels near a profile of e0, htl-b1 far from it.</summary>
    private async Task TravelCatalogAsync(Guid tenantId)
    {
        await Data.ProductAsync(tenantId, "dst-a", RecoServingData.Vec((0, 1)), kind: "destination");
        await Data.ProductAsync(tenantId, "dst-b", RecoServingData.Vec((0, 1), (1, 1)), kind: "destination");
        await Data.ProductAsync(tenantId, "htl-a1", RecoServingData.Vec((0, 1), (2, 0.2f)), kind: "hotel", attributes: """{"destinationId":"dst-a"}""");
        await Data.ProductAsync(tenantId, "htl-a2", RecoServingData.Vec((0, 1), (2, 0.4f)), kind: "hotel", attributes: """{"destinationId":"dst-a"}""");
        await Data.ProductAsync(tenantId, "htl-a3", RecoServingData.Vec((0, 1), (2, 0.6f)), kind: "hotel", attributes: """{"destinationId":"dst-a"}""");
        await Data.ProductAsync(tenantId, "htl-b1", RecoServingData.Vec((9, 1)), kind: "hotel", attributes: """{"destinationId":"dst-b"}""");
    }

    /// <summary>A..E along e0 → e1 (A closest to a profile of e0), all in stock at 50 EUR.</summary>
    private async Task CatalogAsync(Guid tenantId)
    {
        await Data.ProductAsync(tenantId, "A", RecoServingData.Vec((0, 1)));
        await Data.ProductAsync(tenantId, "B", RecoServingData.Vec((0, 1), (1, 0.5f)));
        await Data.ProductAsync(tenantId, "C", RecoServingData.Vec((0, 1), (1, 1)));
        await Data.ProductAsync(tenantId, "D", RecoServingData.Vec((0, 0.5f), (1, 1)));
        await Data.ProductAsync(tenantId, "E", RecoServingData.Vec((1, 1)));
    }

    private async Task<(Guid TenantId, HttpClient Client)> TenantAsync(string name)
    {
        var (tenantId, key) = await Host.CreateTenantWithKeyAsync(name + "-" + Guid.NewGuid().ToString("N")[..6], ApiScopes.RecommendationsRead);
        return (tenantId, Host.ClientWithKey(key));
    }

    private static async Task<RecommendationsResponse> GetAsync(HttpClient client, string url)
    {
        using var response = await client.GetAsync(url, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<RecommendationsResponse>(Json, Ct))!;
    }

    private async Task<IReadOnlyList<string>> WaitForKeysAsync(Guid tenantId, Guid guestId, int count)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (true)
        {
            var keys = await Data.CacheKeysOfAsync(tenantId, guestId);
            if (keys.Count >= count || DateTime.UtcNow > deadline)
            {
                return keys;
            }

            await Task.Delay(50, Ct);
        }
    }

    /// <summary>The read path never calls a chat model (ADR-0011: no LLM on the read path), whatever the slot settings.</summary>
    private void NoChatCalls()
    {
        foreach (var role in Enum.GetValues<AiRole>().Where(r => r != AiRole.Embedding))
        {
            Host.Ai.Chat(role).Requests.ShouldBeEmpty($"the {role} chat client was called");
        }

        Host.Ai.Embeddings.CallCount.ShouldBe(0);
    }

    private static double P(List<double> values, double quantile)
    {
        var sorted = values.Order().ToList();
        return sorted[Math.Min(sorted.Count - 1, (int)Math.Ceiling(quantile * sorted.Count) - 1)];
    }
}
