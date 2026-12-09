using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Memorith.Core.Access;
using Memorith.Core.Guests;
using Memorith.Core.Signals;
using Memorith.Core.Tenancy;
using Memorith.Infrastructure.Persistence;
using Memorith.IntegrationTests.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Memorith.IntegrationTests.Api;

/// <summary>
/// An API host whose tenants accept Skywings' identity providers (ADR-0019): <c>email</c> from the Api's
/// appsettings.json plus <c>membershipId</c> from configuration, and one tenant that accepts only <c>membershipId</c>.
/// </summary>
public sealed class IdentityApiFixture(PostgresFixture postgres) : IAsyncLifetime
{
    /// <summary>The tenant whose own providers replace the defaults: <c>membershipId</c> only, no <c>email</c>.</summary>
    public static readonly Guid MembershipOnlyTenant = Guid.Parse("0193b1d2-6a2e-7c3f-9d4e-5f6a7b8c9d0e");

    public ApiTestHost Host { get; private set; } = null!;

    public async ValueTask InitializeAsync() => Host = await ApiTestHost.StartAsync(postgres, new Dictionary<string, string?>
    {
        ["Identity:Providers:membershipId:Hash"] = "None",
        ["Identity:Providers:loyalty:DataMember"] = "loyaltyNumber",
        [$"Identity:Tenants:{MembershipOnlyTenant}:Providers:membershipId:Hash"] = "None",
    });

    public async ValueTask DisposeAsync() => await Host.DisposeAsync();
}

public sealed class IdentityApiTests(IdentityApiFixture fixture) : IClassFixture<IdentityApiFixture>
{
    private ApiTestHost Host => fixture.Host;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Identifiers_link_the_tenants_providers_and_hash_only_the_hashed_ones()
    {
        var (tenantId, key) = await Host.CreateTenantWithKeyAsync("skywings", ApiScopes.EventsWrite);
        using var client = Host.ClientWithKey(key);

        using var response = await ApiTestHost.PostEventsAsync(client, new
        {
            eventId = "login-1",
            kind = "IDENTITY",
            guestRef = "browser-anna",
            identifiers = new[] { new { provider = "email", id = "Anna@Example.com" }, new { provider = "MembershipId", id = " SW-1042 " } },
            consent = new { personalization = true },
        });

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var payload = (await SignalsAsync(tenantId)).ShouldHaveSingleItem().Payload;
        payload.ShouldNotContain("@");
        var identifiers = JsonDocument.Parse(payload).RootElement.GetProperty("identifiers").EnumerateArray()
            .Select(i => (i.GetProperty("provider").GetString(), i.GetProperty("id").GetString())).ToList();
        identifiers.ShouldBe([("email", EmailHash.Compute("anna@example.com")), ("membershipId", "SW-1042")]);
    }

    [Fact]
    public async Task The_email_shorthand_and_a_data_member_are_identifiers_too()
    {
        var (tenantId, key) = await Host.CreateTenantWithKeyAsync("shorthand", ApiScopes.EventsWrite);
        using var client = Host.ClientWithKey(key);

        using var response = await ApiTestHost.PostEventsAsync(client, new
        {
            eventId = "login-2",
            kind = "IDENTITY",
            guestRef = "browser-b",
            email = "b@example.com",
            identifiers = new[] { new { provider = "email", id = " B@EXAMPLE.com" } },
            data = new { loyaltyNumber = "L-77" },
            consent = new { personalization = true },
        });

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var payload = (await SignalsAsync(tenantId)).ShouldHaveSingleItem().Payload;
        var identifiers = JsonDocument.Parse(payload).RootElement.GetProperty("identifiers").EnumerateArray()
            .Select(i => (i.GetProperty("provider").GetString(), i.GetProperty("id").GetString())).ToList();
        identifiers.ShouldBe([("email", EmailHash.Compute("b@example.com")), ("loyalty", "L-77")], "the same email twice is one identity");
    }

    [Theory]
    [InlineData("loyaltyCard", "L-1", "events[0].identifiers[0].provider")]
    [InlineData("membershipId", "anna@example.com", "events[0].identifiers[0].id")]
    [InlineData("membershipId", " ", "events[0].identifiers[0].id")]
    public async Task An_unknown_provider_or_a_bad_id_rejects_the_request_and_stores_nothing(string provider, string id, string field)
    {
        var (tenantId, key) = await Host.CreateTenantWithKeyAsync("bad-" + provider, ApiScopes.EventsWrite);
        using var client = Host.ClientWithKey(key);

        using var response = await ApiTestHost.PostEventsAsync(client, new
        {
            eventId = "login-3",
            kind = "IDENTITY",
            guestRef = "browser-c",
            identifiers = new[] { new { provider, id } },
            consent = new { personalization = true },
        });

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var problem = await response.Content.ReadFromJsonAsync<ValidationProblemDetails>(Ct);
        problem!.Errors.Keys.ShouldContain(field);
        (await SignalsAsync(tenantId)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_tenant_without_an_email_provider_rejects_the_email_shorthand()
    {
        var tenant = new Tenant(IdentityApiFixture.MembershipOnlyTenant, "membership-only", DateTimeOffset.UtcNow);
        var key = await Host.AddKeyAsync(tenant, [ApiScopes.EventsWrite], DateTimeOffset.UtcNow);
        using var client = Host.ClientWithKey(key);

        using var rejected = await ApiTestHost.PostEventsAsync(client, new
        {
            eventId = "login-4",
            kind = "IDENTITY",
            guestRef = "browser-d",
            email = "d@example.com",
            consent = new { personalization = true },
        });
        using var accepted = await ApiTestHost.PostEventsAsync(client, new
        {
            eventId = "login-5",
            kind = "IDENTITY",
            guestRef = "browser-d",
            identifiers = new[] { new { provider = "membershipId", id = "SW-7" } },
            consent = new { personalization = true },
        });

        rejected.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await rejected.Content.ReadFromJsonAsync<ValidationProblemDetails>(Ct))!.Errors.Keys.ShouldContain("events[0].email");
        accepted.StatusCode.ShouldBe(HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task A_provider_is_a_guest_ref_kind_and_a_hashed_one_is_looked_up_by_its_hash()
    {
        var (tenantId, key) = await Host.CreateTenantWithKeyAsync("guest-ref", ApiScopes.EventsWrite, ApiScopes.MemoryRead);
        using var client = Host.ClientWithKey(key);

        using var byMembership = await ApiTestHost.PostEventsAsync(client, new
        {
            eventId = "view-1", kind = "VIEW", guestRef = "SW-9", guestRefKind = "membershipId", consent = new { personalization = true },
        });
        using var byEmail = await ApiTestHost.PostEventsAsync(client, new
        {
            eventId = "view-2", kind = "VIEW", guestRef = "Erin@Example.com", guestRefKind = "email", consent = new { personalization = true },
        });
        byMembership.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        byEmail.StatusCode.ShouldBe(HttpStatusCode.Accepted);

        await using (var scope = PostgresFixture.CreateScope(Host.Services, tenantId))
        {
            var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
            var links = await db.IdentityLinks.Select(l => new { l.Kind, l.Value }).ToListAsync(Ct);
            links.ShouldContain(l => l.Kind == new IdentityKind("membershipId") && l.Value == "SW-9");
            links.ShouldContain(l => l.Kind == new IdentityKind("email") && l.Value == EmailHash.Compute("erin@example.com"));
        }

        (await client.GetAsync("/v1/guests/SW-9/facts?guestRefKind=membershipId", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.GetAsync("/v1/guests/erin%40example.com/facts?guestRefKind=email", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.GetAsync("/v1/guests/SW-9/facts?guestRefKind=loyaltyCard", Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await client.GetAsync("/v1/guests/erin%40example.com/facts", Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest, "a browser id is never an email");
    }

    [Fact]
    public async Task An_email_the_site_already_hashed_is_stored_as_sent_and_matches_the_plain_email()
    {
        var (tenantId, key) = await Host.CreateTenantWithKeyAsync("prehashed", ApiScopes.EventsWrite, ApiScopes.MemoryRead);
        using var client = Host.ClientWithKey(key);
        var hash = EmailHash.Compute("fay@example.com");

        using var plain = await ApiTestHost.PostEventsAsync(client, new
        {
            eventId = "view-3", kind = "VIEW", guestRef = "Fay@Example.com", guestRefKind = "email", consent = new { personalization = true },
        });
        using var hashed = await ApiTestHost.PostEventsAsync(client, new
        {
            eventId = "login-6",
            kind = "IDENTITY",
            guestRef = "browser-fay",
            identifiers = new[] { new { provider = "email", id = hash.ToUpperInvariant() } },
            consent = new { personalization = true },
        });
        plain.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        hashed.StatusCode.ShouldBe(HttpStatusCode.Accepted);

        var stored = (await SignalsAsync(tenantId)).Single(s => s.EventId == "login-6").Payload;
        var identifiers = JsonDocument.Parse(stored).RootElement.GetProperty("identifiers").EnumerateArray()
            .Select(i => (i.GetProperty("provider").GetString(), i.GetProperty("id").GetString())).ToList();
        identifiers.ShouldBe([("email", hash)], "a hash is kept, not hashed again");

        await using (var scope = PostgresFixture.CreateScope(Host.Services, tenantId))
        {
            var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
            var links = await db.IdentityLinks.Select(l => new { l.Kind, l.Value }).ToListAsync(Ct);
            links.Where(l => l.Kind == new IdentityKind("email")).Select(l => l.Value)
                .ShouldBe([hash], "the plain email is stored as the same hash the site sends");
        }

        (await client.GetAsync($"/v1/guests/{hash}/facts?guestRefKind=email", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private async Task<List<Signal>> SignalsAsync(Guid tenantId)
    {
        await using var scope = PostgresFixture.CreateScope(Host.Services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        return await db.Signals.AsNoTracking().ToListAsync(Ct);
    }
}
