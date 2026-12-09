using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Memorith.Core.Cdp;
using Shouldly;

namespace Memorith.Connectors.Sitecore.Tests;

/// <summary>Contract tests of <see cref="CdpClient"/> against <see cref="CdpStub"/> (T4.1): paths, bodies, auth, the 404s, retries and the rate limit.</summary>
public sealed class CdpClientTests : IAsyncLifetime
{
    private const string Ref = CdpStub.GuestRef;
    private const string ExtensionPath = $"/v2.1/guests/{Ref}/extensions/ext";

    private readonly CdpStub _stub = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _stub.StartAsync();

    public async ValueTask DisposeAsync() => await _stub.DisposeAsync();

    [Fact]
    public async Task A_guest_is_read_with_basic_auth_and_its_identifiers()
    {
        _stub.On("GET", $"/v2.1/guests/{Ref}", new Reply(200, $$"""
            {"href":"https://api-engage-eu.sitecorecloud.io/v2.1/guests/{{Ref}}","ref":"{{Ref}}","guestType":"visitor",
             "identifiers":[{"provider":"email","id":"x@example.com"},{"provider":"memorith","id":"g-1"}],
             "dataExtensions":{"href":"https://api-engage-eu.sitecorecloud.io/v2.1/guests/{{Ref}}/extensions"} }
            """));
        var (client, services) = _stub.Build();
        await using var owned = services;

        var guest = await client.GetGuestAsync(Ref, Ct);

        guest.ShouldNotBeNull();
        guest.Ref.ShouldBe(Ref);
        guest.GuestType.ShouldBe("visitor");
        guest.Identifiers.ShouldBe([new CdpIdentifier("email", "x@example.com"), new CdpIdentifier("memorith", "g-1")]);
        var request = _stub.Requests.ShouldHaveSingleItem();
        request.Header("Authorization").ShouldBe(CdpStub.ExpectedAuthorization);
        request.Header("Accept").ShouldBe("application/json");
    }

    [Fact]
    public async Task An_unknown_guest_is_null_and_not_retried()
    {
        var (client, services) = _stub.Build();
        await using var owned = services;

        (await client.GetGuestAsync(Ref, Ct)).ShouldBeNull();
        (await client.GetDataExtensionAsync(Ref, Ct)).ShouldBeNull();
        _stub.Requests.Count.ShouldBe(2);
    }

    [Fact]
    public async Task A_guest_is_found_by_identifier()
    {
        _stub.On("GET", "/v2.1/guests?identifiers.provider=memorith&identifiers.id=g%201&limit=1", new Reply(200, $$"""
            {"href":"https://api-engage-eu.sitecorecloud.io/v2.1/guests?offset=0&limit=1","offset":0,"limit":1,
             "items":[{"href":"https://api-engage-eu.sitecorecloud.io/v2.1/guests/{{Ref}}"}]}
            """));
        _stub.On("GET", "/v2.1/guests?identifiers.provider=memorith&identifiers.id=none&limit=1", new Reply(200, """{"offset":0,"limit":1,"items":[]}"""));
        var (client, services) = _stub.Build();
        await using var owned = services;

        (await client.FindGuestRefAsync(new CdpIdentifier("memorith", "g 1"), Ct)).ShouldBe(Ref);
        (await client.FindGuestRefAsync(new CdpIdentifier("memorith", "none"), Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task The_data_extension_is_read_without_cdps_own_fields()
    {
        _stub.On("GET", ExtensionPath, new Reply(200, $$"""
            {"href":"https://api-engage-eu.sitecorecloud.io/v2.1/guests/{{Ref}}/extensions/ext","ref":"6a5cb3c2-1a4a-56d8-8a01-1ede232b9db2",
             "name":"ext","key":"default","createdAt":"2026-12-03T16:17:16.000Z","modifiedAt":"2026-12-03T16:17:16.000Z",
             "guest":{"href":"x"},"memoryTravelParty":"family","memoryMaxLayover":2,"memoryBudget":1999.5,"memoryKids":true}
            """));
        var (client, services) = _stub.Build();
        await using var owned = services;

        var values = await client.GetDataExtensionAsync(Ref, Ct);

        values.ShouldNotBeNull();
        values.Keys.Order(StringComparer.Ordinal).ShouldBe(["memoryBudget", "memoryKids", "memoryMaxLayover", "memoryTravelParty"]);
        values["memoryTravelParty"].ShouldBe("family");
        values["memoryMaxLayover"].ShouldBe(2L);
        values["memoryBudget"].ShouldBe(1999.5);
        values["memoryKids"].ShouldBe(true);
    }

    [Fact]
    public async Task An_upsert_patches_only_the_given_keys()
    {
        _stub.On("PATCH", ExtensionPath, new Reply(200, """{"name":"ext","key":"default"}"""));
        var (client, services) = _stub.Build();
        await using var owned = services;

        var result = await client.UpsertDataExtensionAsync(Ref, new Dictionary<string, object> { ["memoryTravelParty"] = "family", ["memoryMaxLayover"] = 2 }, Ct);

        result.ShouldBe(CdpExtensionWrite.Updated);
        var body = JsonDocument.Parse(_stub.Requests.ShouldHaveSingleItem().Body).RootElement;
        body.GetProperty("memoryTravelParty").GetString().ShouldBe("family");
        body.GetProperty("memoryMaxLayover").GetInt32().ShouldBe(2);
        body.TryGetProperty("name", out _).ShouldBeFalse("PATCH sends only the key-value pairs");
    }

    [Fact]
    public async Task An_upsert_creates_the_extension_when_the_guest_has_none()
    {
        _stub.On("PATCH", ExtensionPath, new Reply(404, """{"status":404,"code":404,"message":"The specified resource does not exist."}"""));
        _stub.On("POST", $"/v2.1/guests/{Ref}/extensions", new Reply(201, """{"name":"ext5","key":"default"}"""));
        var (client, services) = _stub.Build(new Dictionary<string, string?> { ["Cdp:DataExtension"] = "ext5" });
        await using var owned = services;
        _stub.On("PATCH", $"/v2.1/guests/{Ref}/extensions/ext5", new Reply(404, "{}"));

        var result = await client.UpsertDataExtensionAsync(Ref, new Dictionary<string, object> { ["memoryTravelParty"] = "family" }, Ct);

        result.ShouldBe(CdpExtensionWrite.Created);
        _stub.Requests.Select(r => r.Method).ShouldBe(["PATCH", "POST"]);
        var create = JsonDocument.Parse(_stub.Requests[1].Body).RootElement;
        create.GetProperty("name").GetString().ShouldBe("ext5");
        create.GetProperty("memoryTravelParty").GetString().ShouldBe("family");
    }

    [Fact]
    public async Task An_upsert_for_an_unknown_guest_writes_nothing()
    {
        _stub.On("PATCH", ExtensionPath, new Reply(404, CdpStub.GuestNotFound));
        _stub.On("POST", $"/v2.1/guests/{Ref}/extensions", new Reply(404, CdpStub.GuestNotFound));
        var (client, services) = _stub.Build();
        await using var owned = services;

        (await client.UpsertDataExtensionAsync(Ref, new Dictionary<string, object> { ["memoryDiet"] = "vegetarian" }, Ct))
            .ShouldBe(CdpExtensionWrite.GuestNotFound);
    }

    [Fact]
    public async Task A_create_that_loses_a_race_patches_again()
    {
        _stub.On("PATCH", ExtensionPath, new Reply(404, "{}"), new Reply(200, "{}"));
        _stub.On("POST", $"/v2.1/guests/{Ref}/extensions", new Reply(409, """{"status":409,"message":"Data extension ext already exists."}"""));
        var (client, services) = _stub.Build();
        await using var owned = services;

        (await client.UpsertDataExtensionAsync(Ref, new Dictionary<string, object> { ["memoryDiet"] = "vegetarian" }, Ct))
            .ShouldBe(CdpExtensionWrite.Updated);
        _stub.Requests.Select(r => r.Method).ShouldBe(["PATCH", "POST", "PATCH"]);
    }

    [Fact]
    public async Task Keys_and_values_cdp_would_reject_fail_before_any_call()
    {
        var (client, services) = _stub.Build();
        await using var owned = services;

        await Should.ThrowAsync<ArgumentException>(() => client.UpsertDataExtensionAsync(Ref, new Dictionary<string, object> { ["memory_travelParty"] = "family" }, Ct));
        await Should.ThrowAsync<ArgumentException>(() => client.UpsertDataExtensionAsync(Ref, new Dictionary<string, object> { ["memoryParty"] = new[] { "a" } }, Ct));
        await Should.ThrowAsync<ArgumentException>(() => client.UpsertDataExtensionAsync(Ref, new Dictionary<string, object> { ["name"] = "ext" }, Ct));
        await Should.ThrowAsync<ArgumentException>(() => client.UpsertDataExtensionAsync(
            Ref, Enumerable.Range(0, 101).ToDictionary(i => $"k{i}", object (i) => i), Ct));
        await Should.ThrowAsync<ArgumentException>(() => client.DeleteDataExtensionKeysAsync(Ref, ["memory-diet"], Ct));
        _stub.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task Keys_are_deleted_by_name_and_an_empty_list_never_empties_the_extension()
    {
        _stub.On("DELETE", $"{ExtensionPath}/fields?name=memoryDiet%7CmemoryOccasion", new Reply(200, """{"name":"ext"}"""));
        var (client, services) = _stub.Build();
        await using var owned = services;

        (await client.DeleteDataExtensionKeysAsync(Ref, [], Ct)).ShouldBeTrue();
        _stub.Requests.ShouldBeEmpty("without names CDP would delete every key");

        (await client.DeleteDataExtensionKeysAsync(Ref, ["memoryDiet", "memoryOccasion"], Ct)).ShouldBeTrue();
        (await client.DeleteDataExtensionKeysAsync("other-guest", ["memoryDiet"], Ct)).ShouldBeFalse("404: nothing to remove");
    }

    [Fact]
    public async Task A_429_is_retried_and_its_Retry_After_honoured()
    {
        _stub.On("GET", $"/v2.1/guests/{Ref}", new Reply(429, """{"status":429}""", RetryAfter: "1"), new Reply(200, $$"""{"ref":"{{Ref}}"}"""));
        var (client, services) = _stub.Build();
        await using var owned = services;

        var started = Stopwatch.GetTimestamp();
        var guest = await client.GetGuestAsync(Ref, Ct);

        guest!.Ref.ShouldBe(Ref);
        _stub.Requests.Select(r => r.Status).ShouldBe([429, 200]);
        Stopwatch.GetElapsedTime(started).ShouldBeGreaterThan(TimeSpan.FromMilliseconds(900), "Retry-After: 1, not the 10 ms base delay");
    }

    [Fact]
    public async Task A_server_error_is_retried_up_to_MaxAttempts_then_fails()
    {
        _stub.On("PATCH", ExtensionPath, new Reply(503, """{"status":503}"""));
        var (client, services) = _stub.Build();
        await using var owned = services;

        var ex = await Should.ThrowAsync<CdpException>(() => client.UpsertDataExtensionAsync(Ref, new Dictionary<string, object> { ["memoryDiet"] = "vegan" }, Ct));

        ex.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        _stub.Requests.Count.ShouldBe(3);
    }

    [Fact]
    public async Task Wrong_credentials_fail_at_once_with_a_hint_and_without_the_token()
    {
        _stub.On("GET", $"/v2.1/guests/{Ref}", new Reply(401, """{"status":401,"message":"Unauthorized"}"""));
        var (client, services) = _stub.Build();
        await using var owned = services;

        var ex = await Should.ThrowAsync<CdpException>(() => client.GetGuestAsync(Ref, Ct));

        ex.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        ex.Message.ShouldContain("Cdp:BaseUrl");
        ex.Message.ShouldNotContain(CdpStub.ApiToken);
        _stub.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Requests_wait_for_the_rate_limit()
    {
        _stub.On("GET", $"/v2.1/guests/{Ref}", new Reply(200, $$"""{"ref":"{{Ref}}"}"""));
        var (client, services) = _stub.Build(new Dictionary<string, string?> { ["Cdp:RequestsPerSecond"] = "2" });
        await using var owned = services;

        var started = Stopwatch.GetTimestamp();
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => client.GetGuestAsync(Ref, Ct)));

        _stub.Requests.Count.ShouldBe(4);
        Stopwatch.GetElapsedTime(started).ShouldBeGreaterThan(TimeSpan.FromMilliseconds(900), "2 per second: the last two wait for the next second");
    }

    [Fact]
    public async Task Missing_settings_fail_on_the_first_call_and_list_every_problem()
    {
        var (client, services) = _stub.Build(new Dictionary<string, string?>
        {
            ["Cdp:BaseUrl"] = null,
            ["Cdp:ApiToken"] = null,
            ["Cdp:DataExtension"] = "memory",
        });
        await using var owned = services;

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => client.GetGuestAsync(Ref, Ct));

        ex.Message.ShouldContain("Cdp:BaseUrl");
        ex.Message.ShouldContain("Cdp:ApiToken");
        ex.Message.ShouldContain("Cdp:DataExtension");
        _stub.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_custom_event_goes_through_the_Edge_proxy_without_credentials()
    {
        _stub.On("POST", "/v1/events/v1.2/events?sitecoreContextId=ctx-123&siteId=skywings", new Reply(201, """
            {"status":"OK","version":"1.2","client_key":"test-client-key","ref":"090c66dc-25c2-4a41-8d8c-302f52db94ce"}
            """));
        var (client, services) = _stub.Build();
        await using var owned = services;

        var eventRef = await client.SendEventAsync(
            new CdpEvent("089f849a-3054-4eeb-976e-4f3bdfe1aea1", "MEMORY_FACT_LEARNED", new Dictionary<string, object> { ["subject"] = "diet", ["confidence"] = 0.9 }, "Home"),
            Ct);

        eventRef.ShouldBe("090c66dc-25c2-4a41-8d8c-302f52db94ce");
        var request = _stub.Requests.ShouldHaveSingleItem();
        request.Header("Authorization").ShouldBeNull("the Edge proxy needs no CDP credentials");
        var body = JsonDocument.Parse(request.Body).RootElement;
        body.GetProperty("browser_id").GetString().ShouldBe("089f849a-3054-4eeb-976e-4f3bdfe1aea1");
        body.GetProperty("type").GetString().ShouldBe("MEMORY_FACT_LEARNED");
        body.GetProperty("channel").GetString().ShouldBe("WEB");
        body.GetProperty("pos").GetString().ShouldBe(string.Empty);
        body.GetProperty("client_key").GetString().ShouldBe(string.Empty);
        body.GetProperty("page").GetString().ShouldBe("Home");
        body.GetProperty("requested_at").GetString()!.ShouldEndWith("Z");
        body.GetProperty("ext").GetProperty("subject").GetString().ShouldBe("diet");
        body.GetProperty("ext").GetProperty("confidence").GetDouble().ShouldBe(0.9);
    }

    [Fact]
    public async Task A_server_event_without_a_page_sends_the_configured_page()
    {
        // Edge answers 400 to an empty page (2026-12-04), so an event from a server carries Cdp:Events:Page.
        _stub.On("POST", "/v1/events/v1.2/events?sitecoreContextId=ctx-123&siteId=skywings", new Reply(201, """
            {"status":"OK","version":"1.2","ref":"5c1e0c7e-58d5-4d8c-9a55-5e8f4f2f8a11"}
            """));
        var (client, services) = _stub.Build();
        await using var owned = services;

        await client.SendEventAsync(
            new CdpEvent("089f849a-3054-4eeb-976e-4f3bdfe1aea1", "MEMORITH_TRAITS", new Dictionary<string, object> { ["memoryTravelParty"] = "family", ["memoryDiet"] = string.Empty }),
            Ct);

        var body = JsonDocument.Parse(_stub.Requests.ShouldHaveSingleItem().Body).RootElement;
        body.GetProperty("page").GetString().ShouldBe("memorith");
        body.GetProperty("ext").GetProperty("memoryDiet").GetString().ShouldBe(string.Empty, "a cleared trait is sent empty");
    }

    [Fact]
    public async Task An_event_needs_a_valid_type_flat_ext_and_the_proxy_settings()
    {
        var (client, services) = _stub.Build();
        await using var owned = services;
        var ext = new Dictionary<string, object> { ["subject"] = "diet" };

        await Should.ThrowAsync<ArgumentException>(() => client.SendEventAsync(new CdpEvent("b-1", "memory fact", ext), Ct));
        await Should.ThrowAsync<ArgumentException>(() => client.SendEventAsync(new CdpEvent("b-1", "MEMORY", new Dictionary<string, object> { ["a"] = new { x = 1 } }), Ct));

        var (noContext, more) = _stub.Build(new Dictionary<string, string?> { ["Cdp:Events:ContextId"] = null });
        await using var ownedMore = more;
        (await Should.ThrowAsync<InvalidOperationException>(() => noContext.SendEventAsync(new CdpEvent("b-1", "MEMORY", ext), Ct)))
            .Message.ShouldContain("Cdp:Events:ContextId");
        _stub.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_headless_personalization_runs_through_callFlows_without_credentials()
    {
        const string Answer = """{"profileId":"p-1","eventType":"MEMORITH_TRAITS","eventCount":1,"latest":{"traits":{"memoryTravelParty":"family"}},"events":[]}""";
        _stub.On("POST", "/v1/personalize/v2/callFlows?siteId=skywings", new Reply(200, Answer));
        var (client, services) = _stub.Build();
        await using var owned = services;

        var json = await client.RunPersonalizationAsync("089f849a-3054-4eeb-976e-4f3bdfe1aea1", "memorith_traits", Ct);

        json.ShouldBe(Answer);
        var request = _stub.Requests.ShouldHaveSingleItem();
        request.Header("Authorization").ShouldBeNull("callFlows needs only the context ID");
        request.Header("x-sitecore-contextid").ShouldBe("ctx-123");
        var body = JsonDocument.Parse(request.Body).RootElement;
        body.GetProperty("browserId").GetString().ShouldBe("089f849a-3054-4eeb-976e-4f3bdfe1aea1");
        body.GetProperty("friendlyId").GetString().ShouldBe("memorith_traits");
        body.GetProperty("clientKey").GetString().ShouldBe(string.Empty);
        body.GetProperty("channel").GetString().ShouldBe("web");
        body.GetProperty("pointOfSale").GetString().ShouldBe("default");
    }

    [Fact]
    public async Task A_missing_personalization_is_null_and_a_bad_friendly_id_fails_before_any_call()
    {
        _stub.On("POST", p => p.StartsWith("/v1/personalize/v2/callFlows", StringComparison.Ordinal), new Reply(404, """{"message":"not found"}"""));
        var (client, services) = _stub.Build();
        await using var owned = services;

        (await client.RunPersonalizationAsync("b-1", "memorith_traits", Ct)).ShouldBeNull();
        await Should.ThrowAsync<ArgumentException>(() => client.RunPersonalizationAsync("b-1", "memorith traits", Ct));
        _stub.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_429_on_a_trait_event_is_retried()
    {
        // The CDP sync's event sink (T4.2) depends on this: a throttled MEMORITH_TRAITS event is sent again, not lost.
        _stub.On(
            "POST",
            "/v1/events/v1.2/events?sitecoreContextId=ctx-123&siteId=skywings",
            new Reply(429, """{"status":429}""", RetryAfter: "1"),
            new Reply(201, """{"status":"OK","version":"1.2","ref":"7d0b6d1e-3f4c-4a55-9f60-0d7c1f2b8e01"}"""));
        var (client, services) = _stub.Build();
        await using var owned = services;

        var eventRef = await client.SendEventAsync(
            new CdpEvent("089f849a-3054-4eeb-976e-4f3bdfe1aea1", "MEMORITH_TRAITS", new Dictionary<string, object> { ["memoryTravelParty"] = "family" }),
            Ct);

        eventRef.ShouldBe("7d0b6d1e-3f4c-4a55-9f60-0d7c1f2b8e01");
        _stub.Requests.Select(r => r.Status).ShouldBe([429, 201]);
        _stub.Requests[1].Body.ShouldBe(_stub.Requests[0].Body, "the same snapshot is sent again");
    }

    [Fact]
    public async Task An_event_the_proxy_does_not_accept_fails()
    {
        _stub.On("POST", p => p.StartsWith("/v1/events/v1.2/events", StringComparison.Ordinal), new Reply(200, """{"status":"ERROR","version":"1.2"}"""));
        var (client, services) = _stub.Build();
        await using var owned = services;

        await Should.ThrowAsync<CdpException>(() => client.SendEventAsync(new CdpEvent("b-1", "MEMORY", new Dictionary<string, object> { ["a"] = 1 }), Ct));
    }
}
