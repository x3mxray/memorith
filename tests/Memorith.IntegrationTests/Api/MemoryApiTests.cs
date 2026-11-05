using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Memorith.Api.Memory;
using Memorith.Core.Access;
using Memorith.Core.Guests;
using Memorith.Core.Memory;
using Memorith.Infrastructure.Persistence;
using Memorith.IntegrationTests.Persistence;
using Memorith.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Memorith.IntegrationTests.Api;

/// <summary>One API host and database for the class; each test uses its own tenants, so tests never share rows.</summary>
public sealed class MemoryApiFixture(PostgresFixture postgres) : IAsyncLifetime
{
    public ApiTestHost Host { get; private set; } = null!;

    public async ValueTask InitializeAsync() => Host = await ApiTestHost.StartAsync(postgres);

    public async ValueTask DisposeAsync() => await Host.DisposeAsync();
}

public sealed class MemoryApiTests(MemoryApiFixture fixture) : IClassFixture<MemoryApiFixture>
{
    private static readonly JsonSerializerOptions Json = CreateJsonOptions();

    private static readonly string[] MemoryScopes = [ApiScopes.MemoryRead, ApiScopes.MemoryWrite];

    private ApiTestHost Host => fixture.Host;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static object Fact(string text = "Wears EU size 43", string subject = "shoe_size", object? value = null, string type = "attribute", bool? consent = true) => new
    {
        type,
        subject,
        predicate = "is",
        value = value ?? new { eu = 43 },
        text,
        consent = new { personalization = consent },
    };

    [Fact]
    public async Task Adding_an_explicit_fact_stores_it_active_with_an_audit_row_and_a_MemoryChanged_message()
    {
        var (tenantId, client) = await TenantAsync("add");
        var guestId = await SeedGuestAsync(tenantId, "browser-1");

        using var response = await client.PostAsJsonAsync("/v1/guests/browser-1/facts", Fact(), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var body = (await response.Content.ReadFromJsonAsync<FactResponse>(Json, Ct))!;
        body.Status.ShouldBe(FactStatus.Active);
        body.Source.ShouldBe(FactSource.Explicit);
        body.Type.ShouldBe(FactType.Attribute);
        body.Value!.ToJsonString().ShouldBe("""{"eu":43}""");
        body.Confidence.ShouldBe(1.0);
        (await response.Content.ReadAsStringAsync(Ct)).ShouldNotContain(guestId.ToString(), customMessage: "the internal guest id is never exposed");

        await using var scope = PostgresFixture.CreateScope(Host.Services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        var fact = await db.MemoryFacts.AsNoTracking().SingleAsync(Ct);
        fact.Id.ShouldBe(body.Id);
        fact.GuestId.ShouldBe(guestId);
        fact.Source.ShouldBe(FactSource.Explicit);
        fact.Embedding!.Value.ToArray().ShouldBe(FakeEmbeddingGenerator.Vector("Wears EU size 43", MemoryFact.EmbeddingDimensions));

        var audit = await db.FactAudits.AsNoTracking().SingleAsync(Ct);
        audit.FactId.ShouldBe(fact.Id);
        audit.Action.ShouldBe(FactAuditAction.Add);
        audit.Actor.ShouldBe("api/test-client");
        audit.Before.ShouldBeNull();
        audit.After!.ShouldContain("Wears EU size 43");
        (await Host.CountEnvelopesMentioningAsync(fact.Id)).ShouldBe(1, "one MemoryChanged in the outbox");
    }

    [Fact]
    public async Task Adding_an_equal_active_fact_again_returns_200_and_writes_nothing()
    {
        var (tenantId, client) = await TenantAsync("add-twice");
        await SeedGuestAsync(tenantId, "browser-1");

        using var first = await client.PostAsJsonAsync("/v1/guests/browser-1/facts", Fact(), Ct);
        using var second = await client.PostAsJsonAsync("/v1/guests/browser-1/facts", Fact(text: "Shoe size is EU 43"), Ct);

        first.StatusCode.ShouldBe(HttpStatusCode.Created);
        second.StatusCode.ShouldBe(HttpStatusCode.OK);
        var created = (await first.Content.ReadFromJsonAsync<FactResponse>(Json, Ct))!;
        (await second.Content.ReadFromJsonAsync<FactResponse>(Json, Ct))!.Id.ShouldBe(created.Id);

        await using var scope = PostgresFixture.CreateScope(Host.Services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        (await db.MemoryFacts.CountAsync(Ct)).ShouldBe(1);
        (await db.FactAudits.CountAsync(Ct)).ShouldBe(1);
        (await Host.CountEnvelopesMentioningAsync(created.Id)).ShouldBe(1);
    }

    [Fact]
    public async Task Listing_returns_active_facts_by_default_with_status_and_type_filters_and_paging()
    {
        var (tenantId, client) = await TenantAsync("list");
        await SeedGuestAsync(tenantId, "browser-1");
        var size = await AddAsync(client, "browser-1", Fact());
        var brand = await AddAsync(client, "browser-1", Fact("Prefers Nike", "brand", "Nike", "preference"));
        var forgotten = await AddAsync(client, "browser-1", Fact("Likes red", "colour", "red", "preference"));
        using (var deleted = await client.DeleteAsync($"/v1/guests/browser-1/facts/{forgotten.Id}", Ct))
        {
            deleted.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }

        var active = await ListAsync(client, "browser-1");
        active.Items.Select(f => f.Id).ShouldBe([brand.Id, size.Id], "newest first");
        active.NextOffset.ShouldBeNull();

        (await ListAsync(client, "browser-1", "?status=erased")).Items.ShouldHaveSingleItem().Id.ShouldBe(forgotten.Id);
        (await ListAsync(client, "browser-1", "?status=all")).Items.Count.ShouldBe(3);
        (await ListAsync(client, "browser-1", "?type=attribute")).Items.ShouldHaveSingleItem().Id.ShouldBe(size.Id);

        var page1 = await ListAsync(client, "browser-1", "?limit=1");
        page1.Items.ShouldHaveSingleItem().Id.ShouldBe(brand.Id);
        page1.NextOffset.ShouldBe(1);
        var page2 = await ListAsync(client, "browser-1", "?limit=1&offset=1");
        page2.Items.ShouldHaveSingleItem().Id.ShouldBe(size.Id);
        page2.NextOffset.ShouldBeNull();

        using var invalid = await client.GetAsync("/v1/guests/browser-1/facts?status=bogus&limit=1000&guestRefKind=email", Ct);
        invalid.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var problem = await invalid.Content.ReadAsStringAsync(Ct);
        problem.ShouldContain("status");
        problem.ShouldContain("limit");
        problem.ShouldContain("guestRefKind");
    }

    [Fact]
    public async Task Deleting_erases_the_fact_in_one_transaction_with_an_audit_row_and_a_MemoryChanged_message()
    {
        var (tenantId, client) = await TenantAsync("delete");
        await SeedGuestAsync(tenantId, "browser-1");
        var fact = await AddAsync(client, "browser-1", Fact());

        using var response = await client.DeleteAsync($"/v1/guests/browser-1/facts/{fact.Id}", Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await using (var scope = PostgresFixture.CreateScope(Host.Services, tenantId))
        {
            var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
            var erased = await db.MemoryFacts.AsNoTracking().SingleAsync(Ct);
            erased.Status.ShouldBe(FactStatus.Erased);
            erased.Text.ShouldBeEmpty();
            erased.Value.ShouldBe("null");
            erased.Embedding.ShouldBeNull();
            erased.ValidTo.ShouldNotBeNull();

            var audits = await db.FactAudits.AsNoTracking().OrderBy(a => a.At).ThenBy(a => a.Action).ToListAsync(Ct);
            audits.Select(a => a.Action).ShouldBe([FactAuditAction.Add, FactAuditAction.Delete]);
            audits.ShouldAllBe(a => a.Actor == "api/test-client");
            audits[0].After.ShouldBeNull("the forgotten content is cleared from earlier audit rows");
            audits[1].Before.ShouldBeNull();
            JsonDocument.Parse(audits[1].After!).RootElement.GetProperty("status").GetString().ShouldBe("erased");
            audits.ShouldAllBe(a => a.After == null || !a.After.Contains("size 43"));
        }

        (await Host.CountEnvelopesMentioningAsync(fact.Id)).ShouldBe(2, "MemoryChanged for the add and for the delete");

        using var again = await client.DeleteAsync($"/v1/guests/browser-1/facts/{fact.Id}", Ct);
        again.StatusCode.ShouldBe(HttpStatusCode.NoContent, "forgetting is idempotent");
        (await Host.CountEnvelopesMentioningAsync(fact.Id)).ShouldBe(2, "a repeat writes and publishes nothing");

        using var unknown = await client.DeleteAsync($"/v1/guests/browser-1/facts/{Guid.CreateVersion7()}", Ct);
        unknown.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Search_returns_the_guest_s_active_facts_by_similarity()
    {
        var (tenantId, client) = await TenantAsync("search");
        await SeedGuestAsync(tenantId, "browser-1");
        var size = await AddAsync(client, "browser-1", Fact());
        await AddAsync(client, "browser-1", Fact("Prefers Nike running shoes", "brand", "Nike", "preference"));
        var forgotten = await AddAsync(client, "browser-1", Fact("Likes red", "colour", "red", "preference"));
        using (var deleted = await client.DeleteAsync($"/v1/guests/browser-1/facts/{forgotten.Id}", Ct))
        {
            deleted.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }

        var calls = Host.Ai.Embeddings.CallCount;
        using var response = await client.PostAsJsonAsync("/v1/guests/browser-1/search", new { query = "Wears EU size 43", limit = 5 }, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        Host.Ai.Embeddings.CallCount.ShouldBe(calls + 1, "the query is embedded through the Embedding role");
        var hits = (await response.Content.ReadFromJsonAsync<SearchFactsResponse>(Json, Ct))!.Items;
        hits.Count.ShouldBe(2, "erased facts are not searched");
        hits[0].Fact.Id.ShouldBe(size.Id);
        hits[0].Score.ShouldBe(1.0, tolerance: 1e-4);
        hits[1].Score.ShouldBeLessThan(hits[0].Score);

        using var strict = await client.PostAsJsonAsync("/v1/guests/browser-1/search", new { query = "Wears EU size 43", minScore = 0.9 }, Ct);
        (await strict.Content.ReadFromJsonAsync<SearchFactsResponse>(Json, Ct))!.Items.ShouldHaveSingleItem().Fact.Id.ShouldBe(size.Id);

        using var invalid = await client.PostAsJsonAsync("/v1/guests/browser-1/search", new { query = "", limit = 0 }, Ct);
        invalid.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task An_unknown_guest_returns_404_on_every_endpoint_and_is_never_created()
    {
        var (tenantId, client) = await TenantAsync("unknown");

        using var list = await client.GetAsync("/v1/guests/nobody/facts", Ct);
        using var add = await client.PostAsJsonAsync("/v1/guests/nobody/facts", Fact(), Ct);
        using var delete = await client.DeleteAsync($"/v1/guests/nobody/facts/{Guid.CreateVersion7()}", Ct);
        using var search = await client.PostAsJsonAsync("/v1/guests/nobody/search", new { query = "size" }, Ct);

        new[] { list, add, delete, search }.ShouldAllBe(r => r.StatusCode == HttpStatusCode.NotFound);
        await using var scope = PostgresFixture.CreateScope(Host.Services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        (await db.Guests.CountAsync(Ct)).ShouldBe(0);
        (await db.IdentityLinks.CountAsync(Ct)).ShouldBe(0);
        (await db.MemoryFacts.CountAsync(Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task Guests_are_found_by_the_other_reference_kinds_too()
    {
        var (tenantId, client) = await TenantAsync("ref-kinds");
        await SeedGuestAsync(tenantId, "cdp-123", IdentityKind.CdpGuestRef);

        using var added = await client.PostAsJsonAsync("/v1/guests/cdp-123/facts?guestRefKind=cdp_guest_ref", Fact(), Ct);
        using var asBrowser = await client.GetAsync("/v1/guests/cdp-123/facts", Ct);

        added.StatusCode.ShouldBe(HttpStatusCode.Created);
        asBrowser.StatusCode.ShouldBe(HttpStatusCode.NotFound, "the default kind is browser_id");
        (await ListAsync(client, "cdp-123", "?guestRefKind=cdp_guest_ref")).Items.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_key_from_another_tenant_cannot_read_add_delete_or_search_its_facts()
    {
        var (tenantA, clientA) = await TenantAsync("iso-a");
        var (tenantB, clientB) = await TenantAsync("iso-b");
        await SeedGuestAsync(tenantA, "shared-browser");
        var factA = await AddAsync(clientA, "shared-browser", Fact());

        // Tenant B has no guest with this reference: nothing of tenant A is reachable, and nothing is created.
        using (var list = await clientB.GetAsync("/v1/guests/shared-browser/facts", Ct))
        using (var add = await clientB.PostAsJsonAsync("/v1/guests/shared-browser/facts", Fact("Prefers Nike", "brand", "Nike"), Ct))
        using (var delete = await clientB.DeleteAsync($"/v1/guests/shared-browser/facts/{factA.Id}", Ct))
        using (var search = await clientB.PostAsJsonAsync("/v1/guests/shared-browser/search", new { query = "Wears EU size 43" }, Ct))
        {
            new[] { list, add, delete, search }.ShouldAllBe(r => r.StatusCode == HttpStatusCode.NotFound);
        }

        // Tenant B's own guest with the same browser id is a different guest: A's fact id is unknown there.
        await SeedGuestAsync(tenantB, "shared-browser");
        (await ListAsync(clientB, "shared-browser")).Items.ShouldBeEmpty();
        using (var delete = await clientB.DeleteAsync($"/v1/guests/shared-browser/facts/{factA.Id}", Ct))
        {
            delete.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }

        using (var search = await clientB.PostAsJsonAsync("/v1/guests/shared-browser/search", new { query = "Wears EU size 43" }, Ct))
        {
            (await search.Content.ReadFromJsonAsync<SearchFactsResponse>(Json, Ct))!.Items.ShouldBeEmpty();
        }

        var factB = await AddAsync(clientB, "shared-browser", Fact());
        factB.Id.ShouldNotBe(factA.Id, "an equal fact in tenant A does not make tenant B's add a no-op");

        (await ListAsync(clientA, "shared-browser")).Items.ShouldHaveSingleItem().Id.ShouldBe(factA.Id);
        (await ListAsync(clientA, "shared-browser")).Items[0].Status.ShouldBe(FactStatus.Active);
        await using var scope = PostgresFixture.CreateScope(Host.Services, tenantA);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        (await db.FactAudits.CountAsync(Ct)).ShouldBe(1, "tenant B wrote nothing in tenant A");
    }

    [Fact]
    public async Task A_key_without_the_memory_scopes_gets_403()
    {
        var (tenantId, writeOnlyEvents) = await Host.CreateTenantWithKeyAsync("no-memory-scope", ApiScopes.EventsWrite);
        await SeedGuestAsync(tenantId, "browser-1");
        var readOnlyKey = await AddKeyAsync(tenantId, ApiScopes.MemoryRead);
        using var events = Host.ClientWithKey(writeOnlyEvents);
        using var readOnly = Host.ClientWithKey(readOnlyKey);
        var factId = Guid.CreateVersion7();

        using (var list = await events.GetAsync("/v1/guests/browser-1/facts", Ct))
        using (var add = await events.PostAsJsonAsync("/v1/guests/browser-1/facts", Fact(), Ct))
        using (var delete = await events.DeleteAsync($"/v1/guests/browser-1/facts/{factId}", Ct))
        using (var search = await events.PostAsJsonAsync("/v1/guests/browser-1/search", new { query = "size" }, Ct))
        {
            new[] { list, add, delete, search }.ShouldAllBe(r => r.StatusCode == HttpStatusCode.Forbidden);
        }

        using (var list = await readOnly.GetAsync("/v1/guests/browser-1/facts", Ct))
        using (var add = await readOnly.PostAsJsonAsync("/v1/guests/browser-1/facts", Fact(), Ct))
        using (var delete = await readOnly.DeleteAsync($"/v1/guests/browser-1/facts/{factId}", Ct))
        {
            list.StatusCode.ShouldBe(HttpStatusCode.OK);
            add.StatusCode.ShouldBe(HttpStatusCode.Forbidden, "adding needs memory:write");
            delete.StatusCode.ShouldBe(HttpStatusCode.Forbidden, "deleting needs memory:write");
        }

        using var anonymous = Host.ClientWithKey(null);
        using var unauthenticated = await anonymous.GetAsync("/v1/guests/browser-1/facts", Ct);
        unauthenticated.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        await using var scope = PostgresFixture.CreateScope(Host.Services, tenantId);
        (await scope.ServiceProvider.GetRequiredService<MemorithDbContext>().MemoryFacts.CountAsync(Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task Facts_without_consent_or_in_a_sensitive_category_are_refused_and_invalid_facts_get_400()
    {
        var (tenantId, client) = await TenantAsync("guards");
        await SeedGuestAsync(tenantId, "browser-1");

        using var noConsent = await client.PostAsJsonAsync("/v1/guests/browser-1/facts", Fact(consent: false), Ct);
        using var sensitive = await client.PostAsJsonAsync(
            "/v1/guests/browser-1/facts", Fact("Was diagnosed with diabetes", "medical_condition", "diabetes"), Ct);
        using var invalid = await client.PostAsJsonAsync(
            "/v1/guests/browser-1/facts", new { type = "attribute", subject = "", predicate = "is", text = "x", confidence = 2.0 }, Ct);
        using var unknownType = await client.PostAsJsonAsync("/v1/guests/browser-1/facts", Fact(type: "horoscope"), Ct);

        noConsent.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        (await noConsent.Content.ReadAsStringAsync(Ct)).ShouldContain("no_consent");
        sensitive.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        var sensitiveBody = await sensitive.Content.ReadAsStringAsync(Ct);
        sensitiveBody.ShouldContain("sensitive_category");
        sensitiveBody.ShouldContain("health");
        invalid.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var problem = await invalid.Content.ReadAsStringAsync(Ct);
        problem.ShouldContain("subject");
        problem.ShouldContain("value");
        problem.ShouldContain("confidence");
        unknownType.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        await using var scope = PostgresFixture.CreateScope(Host.Services, tenantId);
        (await scope.ServiceProvider.GetRequiredService<MemorithDbContext>().MemoryFacts.CountAsync(Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task Email_addresses_in_an_explicit_fact_are_redacted()
    {
        var (tenantId, client) = await TenantAsync("redact");
        await SeedGuestAsync(tenantId, "browser-1");

        var fact = await AddAsync(client, "browser-1", Fact("Send offers to jane@example.com", "contact", "jane@example.com", "preference"));

        fact.Text.ShouldBe("Send offers to [email]");
        fact.Value!.GetValue<string>().ShouldBe("[email]");
    }

    [Fact]
    public async Task The_OpenAPI_document_describes_the_memory_endpoints()
    {
        using var client = Host.CreateClient();

        var document = await client.GetStringAsync("/openapi/v1.json", Ct);

        document.ShouldContain("/v1/guests/{guestRef}/facts");
        document.ShouldContain("/v1/guests/{guestRef}/facts/{factId}");
        document.ShouldContain("/v1/guests/{guestRef}/search");
        document.ShouldContain("guestRefKind");
        document.ShouldContain("\"life_event\"");
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower));
        return options;
    }

    private async Task<(Guid TenantId, HttpClient Client)> TenantAsync(string name)
    {
        var (tenantId, key) = await Host.CreateTenantWithKeyAsync(name, MemoryScopes);
        return (tenantId, Host.ClientWithKey(key));
    }

    private async Task<string> AddKeyAsync(Guid tenantId, params string[] scopes)
    {
        await using var scope = PostgresFixture.CreateScope(Host.Services, tenantId);
        var tenant = await scope.ServiceProvider.GetRequiredService<MemorithDbContext>().Tenants.SingleAsync(t => t.Id == tenantId, Ct);
        return await Host.AddKeyAsync(tenant, scopes, DateTimeOffset.UtcNow);
    }

    private async Task<Guid> SeedGuestAsync(Guid tenantId, string reference, IdentityKind kind = IdentityKind.BrowserId)
    {
        var now = DateTimeOffset.UtcNow;
        var guest = new Guest(Guid.CreateVersion7(), tenantId, now);
        await using var scope = PostgresFixture.CreateScope(Host.Services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        db.Guests.Add(guest);
        db.IdentityLinks.Add(new IdentityLink(Guid.CreateVersion7(), tenantId, guest.Id, kind, reference, now));
        await db.SaveChangesAsync(Ct);
        return guest.Id;
    }

    private static async Task<FactResponse> AddAsync(HttpClient client, string guestRef, object fact)
    {
        using var response = await client.PostAsJsonAsync($"/v1/guests/{guestRef}/facts", fact, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<FactResponse>(Json, Ct))!;
    }

    private static async Task<FactListResponse> ListAsync(HttpClient client, string guestRef, string query = "")
    {
        using var response = await client.GetAsync($"/v1/guests/{guestRef}/facts{query}", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<FactListResponse>(Json, Ct))!;
    }
}
