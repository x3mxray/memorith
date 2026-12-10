using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Memorith.Api.Erasure;
using Memorith.Api.Events;
using Memorith.Core.Access;
using Memorith.Core.Guests;
using Memorith.Infrastructure.Persistence;
using Memorith.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Memorith.IntegrationTests.Api;

/// <summary>
/// The erasure endpoints on the API alone (T5.1): no Workers run here, so a request stays pending, which shows what the API
/// does by itself: the guest is blocked at once, <c>GuestErased</c> is in the outbox, and asking again returns the same erasure.
/// The Workers' half is in <c>ErasureScenarioTests</c>.
/// </summary>
public sealed class ErasureApiTests(MemoryApiFixture fixture) : IClassFixture<MemoryApiFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private ApiTestHost Host => fixture.Host;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Erasing_blocks_the_guest_at_once_and_publishes_GuestErased()
    {
        var (tenantId, client) = await TenantAsync("erase", ApiScopes.GuestsErase, ApiScopes.EventsWrite, ApiScopes.MemoryRead);
        var guestId = await SeedGuestAsync(tenantId, "browser-erase");

        using var response = await client.PostAsync("/v1/guests/browser-erase/erase", null, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var text = await response.Content.ReadAsStringAsync(Ct);
        text.ShouldNotContain(guestId.ToString(), customMessage: "the internal guest id is never exposed");
        var body = JsonSerializer.Deserialize<ErasureResponse>(text, Json)!;
        body.Status.ShouldBe("pending");
        body.Cdp.ShouldBe("pending");
        body.CompletedAt.ShouldBeNull();
        body.StatusUrl.ShouldBe($"/v1/erasures/{body.ErasureId}");
        response.Headers.Location!.ToString().ShouldBe(body.StatusUrl);

        await using (var scope = PostgresFixture.CreateScope(Host.Services, tenantId))
        {
            var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
            (await db.Guests.AsNoTracking().SingleAsync(g => g.Id == guestId, Ct)).Status.ShouldBe(GuestStatus.Erasing);
            var request = await db.ErasureRequests.AsNoTracking().SingleAsync(Ct);
            (request.Id, request.GuestId, request.Status, request.RequestedBy).ShouldBe((body.ErasureId, guestId, ErasureStatus.Pending, "api/test-client"));
            request.RetryAt.ShouldNotBeNull("the timer's safety net, in case the message is lost");
        }

        (await Host.CountEnvelopesMentioningAsync(body.ErasureId)).ShouldBe(1, "one GuestErased in the outbox");

        // While it runs: the status says pending, events are dropped, memory reads find no guest.
        var status = await client.GetFromJsonAsync<ErasureResponse>(body.StatusUrl, Json, Ct);
        status!.Status.ShouldBe("pending");

        using var events = await ApiTestHost.PostEventsAsync(client, new
        {
            eventId = "after-erase-1",
            kind = "VIEW",
            guestRef = "browser-erase",
            data = new { sku = "SKU-1" },
            consent = new { personalization = true },
        });
        var result = (await events.Content.ReadFromJsonAsync<EventsAcceptedResponse>(Json, Ct))!.Results.ShouldHaveSingleItem();
        (result.Outcome, result.Reason).ShouldBe((EventOutcome.Dropped, "guest_erased"));

        using var facts = await client.GetAsync("/v1/guests/browser-erase/facts", Ct);
        facts.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Asking_again_while_it_runs_returns_the_same_erasure()
    {
        var (tenantId, client) = await TenantAsync("erase-twice", ApiScopes.GuestsErase);
        await SeedGuestAsync(tenantId, "browser-twice");

        using var first = await client.PostAsync("/v1/guests/browser-twice/erase", null, Ct);
        using var second = await client.PostAsync("/v1/guests/browser-twice/erase", null, Ct);

        second.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var a = (await first.Content.ReadFromJsonAsync<ErasureResponse>(Json, Ct))!;
        var b = (await second.Content.ReadFromJsonAsync<ErasureResponse>(Json, Ct))!;
        b.ErasureId.ShouldBe(a.ErasureId);
        (await Host.CountEnvelopesMentioningAsync(a.ErasureId)).ShouldBe(1, "no second GuestErased");
    }

    [Fact]
    public async Task A_merged_reference_erases_the_guest_it_was_merged_into()
    {
        var (tenantId, client) = await TenantAsync("erase-merged", ApiScopes.GuestsErase);
        var target = await SeedGuestAsync(tenantId, "browser-target");
        var source = await SeedGuestAsync(tenantId, "browser-source");
        await using (var scope = PostgresFixture.CreateScope(Host.Services, tenantId))
        {
            var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
            (await db.Guests.SingleAsync(g => g.Id == source, Ct)).MergeInto(target);
            await db.SaveChangesAsync(Ct);
        }

        using var response = await client.PostAsync("/v1/guests/browser-source/erase", null, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        await using (var scope = PostgresFixture.CreateScope(Host.Services, tenantId))
        {
            var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
            (await db.ErasureRequests.AsNoTracking().SingleAsync(Ct)).GuestId.ShouldBe(target);
            (await db.Guests.AsNoTracking().SingleAsync(g => g.Id == target, Ct)).Status.ShouldBe(GuestStatus.Erasing);
        }
    }

    [Fact]
    public async Task Erasure_needs_its_own_scope_and_stays_in_the_tenant()
    {
        var (tenantId, eraser) = await TenantAsync("erase-scope", ApiScopes.GuestsErase);
        await SeedGuestAsync(tenantId, "browser-scope");
        var (_, other) = await TenantAsync("erase-other", ApiScopes.GuestsErase);
        var (_, head) = await TenantAsync("erase-head", [.. ApiScopes.Default]);

        using (var forbidden = await head.PostAsync("/v1/guests/browser-scope/erase", null, Ct))
        {
            forbidden.StatusCode.ShouldBe(HttpStatusCode.Forbidden, "a site head's default key can't erase");
        }

        using (var unknown = await eraser.PostAsync("/v1/guests/nobody/erase", null, Ct))
        {
            unknown.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }

        using (var otherTenant = await other.PostAsync("/v1/guests/browser-scope/erase", null, Ct))
        {
            otherTenant.StatusCode.ShouldBe(HttpStatusCode.NotFound, "another tenant's guest is unknown");
        }

        using var accepted = await eraser.PostAsync("/v1/guests/browser-scope/erase", null, Ct);
        var body = (await accepted.Content.ReadFromJsonAsync<ErasureResponse>(Json, Ct))!;
        using (var foreign = await other.GetAsync(body.StatusUrl, Ct))
        {
            foreign.StatusCode.ShouldBe(HttpStatusCode.NotFound, "another tenant can't see the erasure");
        }

        using (var missing = await eraser.GetAsync($"/v1/erasures/{Guid.NewGuid()}", Ct))
        {
            missing.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }
    }

    private async Task<(Guid TenantId, HttpClient Client)> TenantAsync(string name, params string[] scopes)
    {
        var (tenantId, key) = await Host.CreateTenantWithKeyAsync(name, scopes);
        return (tenantId, Host.ClientWithKey(key));
    }

    private async Task<Guid> SeedGuestAsync(Guid tenantId, string browserId)
    {
        var now = DateTimeOffset.UtcNow;
        var guest = new Guest(Guid.CreateVersion7(), tenantId, now);
        await using var scope = PostgresFixture.CreateScope(Host.Services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        db.Guests.Add(guest);
        db.IdentityLinks.Add(new IdentityLink(Guid.CreateVersion7(), tenantId, guest.Id, IdentityKind.BrowserId, browserId, now));
        await db.SaveChangesAsync(Ct);
        return guest.Id;
    }
}
