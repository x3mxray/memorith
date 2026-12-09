using System.Text.Json;
using Memorith.Core.Catalog;
using Shouldly;

namespace Memorith.Connectors.Sitecore.ExperienceEdge.Tests;

/// <summary>
/// Contract tests of <see cref="ExperienceEdgeCatalogSource"/> against a stub Experience Edge served over HTTP (T4d.3): paging,
/// relations from link fields, mapping with the travel Edge example, authentication, empty pages, 429 backoff and errors.
/// </summary>
public sealed class ExperienceEdgeCatalogSourceTests : IAsyncLifetime
{
    private const string Bali = "11111111-aaaa-4bbb-8ccc-000000000001";
    private const string Maldives = "11111111-aaaa-4bbb-8ccc-000000000002";
    private const string Lisbon = "11111111-aaaa-4bbb-8ccc-000000000003";

    private readonly EdgeStub _edge = new();

    public async ValueTask InitializeAsync() => await _edge.StartAsync();

    public ValueTask DisposeAsync() => _edge.DisposeAsync();

    private void AnswerTravelCatalog()
    {
        _edge.Answer(EdgeStub.DestinationTemplate, "destinations-page1.json");
        _edge.Answer(EdgeStub.DestinationTemplate, "destinations-page2.json", after: "ZGVzdC0y");
        _edge.Answer(EdgeStub.HotelTemplate, "hotels-page1.json");
    }

    private async Task<Dictionary<string, ProductData>> MapTravelCatalogAsync()
    {
        AnswerTravelCatalog();
        var (source, mapper, services) = _edge.Build();
        using (services)
        {
            var results = (await EdgeStub.ReadAllAsync(source)).Select(mapper.Map).ToList();
            results.ShouldAllBe(r => r.IsSuccess, string.Join("; ", results.SelectMany(r => r.Errors)));
            return results.ToDictionary(r => r.Sku!, r => r.Product!);
        }
    }

    [Fact]
    public async Task Reads_every_page_of_every_kind_and_tags_records_with_the_kind()
    {
        AnswerTravelCatalog();
        var (source, _, services) = _edge.Build();
        using var provider = services;

        var records = await EdgeStub.ReadAllAsync(source);

        source.Name.ShouldBe("edge");
        records.ShouldAllBe(r => r.Error == null);
        records.Count(r => r.Kind == "destination").ShouldBe(3);
        records.Count(r => r.Kind == "hotel").ShouldBe(4, "the example reads hotel options with LinkedOnly, so the unlinked one is skipped");
        records[0].Location.ShouldBe($"edge:destination[0] {Bali}");
        records[2].Location.ShouldBe($"edge:destination[2] {Lisbon}");
    }

    [Fact]
    public async Task Requests_carry_the_key_the_filters_and_the_cursor()
    {
        AnswerTravelCatalog();
        var (source, _, services) = _edge.Build();
        using var provider = services;

        await EdgeStub.ReadAllAsync(source);

        var requests = _edge.Requests;
        requests.Count.ShouldBe(3);
        requests.Select(r => r.Header("sc_apikey")).ShouldAllBe(key => key == EdgeStub.ApiKey);

        var first = requests[0].Variables;
        first.GetProperty("template").GetString().ShouldBe(EdgeStub.DestinationTemplate);
        first.GetProperty("root").GetString().ShouldBe("{A0000000-0000-0000-0000-00000000DE57}");
        first.GetProperty("language").GetString().ShouldBe("en");
        first.GetProperty("first").GetInt32().ShouldBe(2);
        first.GetProperty("after").ValueKind.ShouldBe(JsonValueKind.Null);
        requests[1].Variables.GetProperty("after").GetString().ShouldBe("ZGVzdC0y");
        requests[2].Variables.GetProperty("template").GetString().ShouldBe(EdgeStub.HotelTemplate);

        requests[0].Json.GetProperty("query").GetString().ShouldBe(ExperienceEdgeCatalogSource.SearchQuery);
    }

    [Fact]
    public async Task Destinations_map_with_the_travel_edge_example()
    {
        var products = await MapTravelCatalogAsync();

        var bali = products[Bali];
        bali.Kind.ShouldBe("destination");
        bali.Name.ShouldBe("Bali");
        bali.Description.ShouldBe("Volcanic island of rice terraces and calm bays.");
        bali.Categories.ShouldBe(["Beach"], "the label's Title, not its display name");
        bali.Price.ShouldBe(899m);
        bali.Url.ShouldBe("/Destinations/Bali");
        bali.ImageUrl.ShouldBe("https://edge.sitecorecloud.io/media/bali.jpg");
        products[Maldives].Price.ShouldBe(1890m, "a number sent as text is coerced");

        using var attributes = JsonDocument.Parse(bali.Attributes);
        var root = attributes.RootElement;
        root.GetProperty("directFromDXB").GetBoolean().ShouldBeTrue();
        root.GetProperty("flightHoursFromDXB").GetInt32().ShouldBe(9);
        root.GetProperty("seasons").EnumerateArray().Select(s => s.GetString()).ShouldBe(["spring", "summer"]);
        root.GetProperty("activities").EnumerateArray().Select(s => s.GetString()).ShouldBe(["surfing", "temples"]);
        root.GetProperty("price").GetString().ShouldBe("from $899", "the display text stays an attribute");
        root.GetProperty("itemPath").GetString()!.ShouldEndWith("/Destinations/Bali");
        root.TryGetProperty("hotels", out _).ShouldBeFalse("ignored: the relation lives on the hotels");
        root.TryGetProperty("content", out _).ShouldBeFalse("ignored");
        root.TryGetProperty("label", out _).ShouldBeFalse("label is the destination's category");
    }

    [Fact]
    public async Task Hotel_options_get_the_id_of_every_destination_that_links_them()
    {
        var products = await MapTravelCatalogAsync();

        string? Relation(string id)
        {
            using var attributes = JsonDocument.Parse(products[id].Attributes);
            return attributes.RootElement.TryGetProperty("destinationId", out var value) ? value.GetRawText() : null;
        }

        Relation("22222222-aaaa-4bbb-8ccc-000000000001").ShouldBe($"\"{Bali}\"");
        Relation("22222222-aaaa-4bbb-8ccc-000000000002").ShouldBe($"[\"{Bali}\",\"{Maldives}\"]", "linked by two destinations");
        Relation("22222222-aaaa-4bbb-8ccc-000000000003").ShouldBe($"\"{Maldives}\"");
        Relation("22222222-aaaa-4bbb-8ccc-000000000004").ShouldBe($"\"{Lisbon}\"", "linked from the second page");
        products.ShouldNotContainKey("22222222-aaaa-4bbb-8ccc-000000000005", "not linked by any destination (LinkedOnly)");

        var family = products["22222222-aaaa-4bbb-8ccc-000000000001"];
        family.Kind.ShouldBe("hotel");
        family.Name.ShouldBe("Family Resorts");
        family.Description.ShouldStartWith("Garden villas");
        family.Categories.ShouldBeNull();
        using var hotel = JsonDocument.Parse(family.Attributes);
        hotel.RootElement.GetProperty("kidsClub").GetBoolean().ShouldBeTrue();
        hotel.RootElement.GetProperty("vegetarianFriendly").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task Without_LinkedOnly_an_unlinked_item_is_read_without_the_relation()
    {
        AnswerTravelCatalog();
        var (source, mapper, services) = _edge.Build(new Dictionary<string, string?> { ["Catalog:Edge:Queries:1:LinkedOnly"] = "false" });
        using var provider = services;

        var records = await EdgeStub.ReadAllAsync(source);

        records.Count(r => r.Kind == "hotel").ShouldBe(5);
        var orphan = mapper.Map(records.Single(r => r.Location.EndsWith("22222222-aaaa-4bbb-8ccc-000000000005", StringComparison.Ordinal)));
        orphan.Product!.Attributes.ShouldNotContain("destinationId");
    }

    [Fact]
    public async Task Linking_queries_run_first_whatever_the_configured_order()
    {
        AnswerTravelCatalog();
        // Hotels configured first: the destination query still runs first, so the relation is known.
        var (source, mapper, services) = _edge.Build(
            new Dictionary<string, string?>
            {
                ["Catalog:Edge:Queries:0:Kind"] = "hotel",
                ["Catalog:Edge:Queries:0:Root"] = "hotels-root",
                ["Catalog:Edge:Queries:0:Template"] = EdgeStub.HotelTemplate,
                ["Catalog:Edge:Queries:1:Kind"] = "destination",
                ["Catalog:Edge:Queries:1:Root"] = "destinations-root",
                ["Catalog:Edge:Queries:1:Template"] = EdgeStub.DestinationTemplate,
                ["Catalog:Edge:Queries:1:Links:0:Field"] = "hotels",
                ["Catalog:Edge:Queries:1:Links:0:Attribute"] = "destinationId",
            },
            sample: false);
        using var provider = services;

        var records = await EdgeStub.ReadAllAsync(source);

        records[0].Kind.ShouldBe("destination");
        var lisbonHotel = mapper.Map(records.Single(r => r.Location.EndsWith("22222222-aaaa-4bbb-8ccc-000000000004", StringComparison.Ordinal)));
        lisbonHotel.Product!.Attributes.ShouldContain(Lisbon);
    }

    [Fact]
    public async Task A_context_id_goes_in_the_query_string_instead_of_a_key()
    {
        _edge.On(r => r.ContextId == "ctx-live-123", Reply.File("empty-page.json"));
        var (source, _, services) = _edge.Build(new Dictionary<string, string?>
        {
            ["Catalog:Edge:ApiKey"] = null,
            ["Catalog:Edge:ContextId"] = "ctx-live-123",
        });
        using var provider = services;

        (await EdgeStub.ReadAllAsync(source)).ShouldBeEmpty();

        _edge.Statuses.ShouldBe([200, 200], "one empty page per kind, both matched by the context id");
        _edge.Requests.Select(r => r.Header("sc_apikey")).ShouldAllBe(key => key == null);
    }

    [Fact]
    public async Task An_empty_page_ends_the_kind_without_records()
    {
        _edge.Answer(EdgeStub.DestinationTemplate, "empty-page.json");
        _edge.Answer(EdgeStub.HotelTemplate, "hotels-page1.json");
        // Without LinkedOnly: with no destinations, a linked-only kind would have no records either.
        var (source, _, services) = _edge.Build(new Dictionary<string, string?> { ["Catalog:Edge:Queries:1:LinkedOnly"] = "false" });
        using var provider = services;

        var records = await EdgeStub.ReadAllAsync(source);

        records.ShouldAllBe(r => r.Kind == "hotel");
        records.Count.ShouldBe(5);
        _edge.Requests.Count.ShouldBe(2);
    }

    [Fact]
    public async Task An_empty_page_that_claims_more_results_also_ends_the_kind()
    {
        const string body = """{ "data": { "search": { "pageInfo": { "endCursor": "next", "hasNext": true }, "results": [] } } }""";
        _edge.On(EdgeStub.Query(EdgeStub.DestinationTemplate), Reply.Json(body));
        _edge.Answer(EdgeStub.HotelTemplate, "empty-page.json");
        var (source, _, services) = _edge.Build();
        using var provider = services;

        (await EdgeStub.ReadAllAsync(source)).ShouldBeEmpty();
        _edge.Requests.Count.ShouldBe(2);
    }

    [Fact]
    public async Task A_429_is_retried_after_the_retry_after_delay()
    {
        _edge.On(
            EdgeStub.Query(EdgeStub.DestinationTemplate),
            Reply.Json("""{ "message": "Too Many Requests" }""", 429, retryAfter: "0"),
            Reply.File("destinations-page2.json"));
        _edge.Answer(EdgeStub.HotelTemplate, "empty-page.json");
        var (source, _, services) = _edge.Build();
        using var provider = services;

        var records = await EdgeStub.ReadAllAsync(source);

        records.Count.ShouldBe(1);
        _edge.Statuses.ShouldBe([429, 200, 200]);
    }

    [Fact]
    public async Task Server_errors_back_off_and_retry()
    {
        _edge.On(
            EdgeStub.Query(EdgeStub.DestinationTemplate),
            Reply.Json("{}", 503),
            Reply.Json("{}", 502),
            Reply.File("destinations-page2.json"));
        _edge.Answer(EdgeStub.HotelTemplate, "empty-page.json");
        var (source, _, services) = _edge.Build();
        using var provider = services;

        (await EdgeStub.ReadAllAsync(source)).Count.ShouldBe(1);
        _edge.Statuses.ShouldBe([503, 502, 200, 200]);
    }

    [Fact]
    public async Task Throttling_that_never_ends_fails_the_read_after_the_last_attempt()
    {
        _edge.On(_ => true, Reply.Json("{}", 429, retryAfter: "0"));
        var (source, _, services) = _edge.Build();
        using var provider = services;

        var error = await Should.ThrowAsync<ExperienceEdgeException>(() => EdgeStub.ReadAllAsync(source));

        error.Message.ShouldContain("after 3 attempt(s)");
        error.Message.ShouldContain("429");
        _edge.Requests.Count.ShouldBe(3, "MaxAttempts, and no extra retries from a resilience handler");
    }

    [Fact]
    public async Task An_unauthorized_key_fails_at_once_with_a_hint()
    {
        _edge.On(_ => true, Reply.Json("""{ "message": "Unauthorized" }""", 401));
        var (source, _, services) = _edge.Build();
        using var provider = services;

        var error = await Should.ThrowAsync<ExperienceEdgeException>(() => EdgeStub.ReadAllAsync(source));

        error.Message.ShouldContain("401");
        error.Message.ShouldContain("Catalog:Edge:ApiKey");
        _edge.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task GraphQL_errors_fail_the_read_and_suggest_a_smaller_page_when_too_complex()
    {
        _edge.Answer(EdgeStub.DestinationTemplate, "error-too-complex.json");
        var (source, _, services) = _edge.Build();
        using var provider = services;

        var error = await Should.ThrowAsync<ExperienceEdgeException>(() => EdgeStub.ReadAllAsync(source));

        error.Message.ShouldContain("Query is too complex");
        error.Message.ShouldContain("Catalog:Edge:PageSize");
        _edge.Requests.Count.ShouldBe(1, "a GraphQL error is not retried");
    }

    [Fact]
    public async Task A_cursor_that_repeats_fails_instead_of_looping()
    {
        _edge.Answer(EdgeStub.DestinationTemplate, "destinations-page1.json");
        _edge.Answer(EdgeStub.DestinationTemplate, "destinations-page1.json", after: "ZGVzdC0y");
        var (source, _, services) = _edge.Build();
        using var provider = services;

        var error = await Should.ThrowAsync<ExperienceEdgeException>(() => EdgeStub.ReadAllAsync(source));

        error.Message.ShouldContain("a cursor it gave before");
        _edge.Requests.Count.ShouldBe(2);
    }

    [Fact]
    public async Task A_custom_query_is_sent_as_configured_and_its_results_normalized()
    {
        const string custom = "query Custom($language: String!, $first: Int!, $after: String) { search(first: $first, after: $after) { pageInfo { endCursor hasNext } results { id name } } }";
        const string body = """{ "data": { "search": { "pageInfo": { "hasNext": false }, "results": [ { "id": "{66666666-AAAA-4BBB-8CCC-000000000001}", "name": "Offer", "headline": { "jsonValue": { "value": "Spring sale" } } } ] } } }""";
        _edge.On(_ => true, Reply.Json(body));
        var (source, _, services) = _edge.Build(
            new Dictionary<string, string?>
            {
                ["Catalog:Edge:Queries:0:Kind"] = "offer",
                ["Catalog:Edge:Queries:0:Query"] = custom,
            },
            sample: false);
        using var provider = services;

        var records = await EdgeStub.ReadAllAsync(source);

        var offer = records.ShouldHaveSingleItem().Value!.Value;
        offer.GetProperty("id").GetString().ShouldBe("66666666-aaaa-4bbb-8ccc-000000000001");
        offer.GetProperty("headline").GetString().ShouldBe("Spring sale");
        var request = _edge.Requests.ShouldHaveSingleItem();
        request.Json.GetProperty("query").GetString().ShouldBe(custom);
        request.Variables.TryGetProperty("template", out _).ShouldBeFalse();
    }
}
