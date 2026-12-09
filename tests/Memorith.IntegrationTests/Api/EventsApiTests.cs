using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Memorith.Api.Events;
using Memorith.Core.Access;
using Memorith.Core.Guests;
using Memorith.Core.Tenancy;
using Memorith.Infrastructure.Persistence;
using Memorith.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Memorith.IntegrationTests.Api;

/// <summary>One API host and database for the class; each test uses its own tenants, so tests never share rows.</summary>
public sealed class EventsApiFixture(PostgresFixture postgres) : IAsyncLifetime
{
    public ApiTestHost Host { get; private set; } = null!;

    public async ValueTask InitializeAsync() => Host = await ApiTestHost.StartAsync(postgres);

    public async ValueTask DisposeAsync() => await Host.DisposeAsync();
}

public sealed class EventsApiTests(EventsApiFixture fixture, PostgresFixture postgres) : IClassFixture<EventsApiFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private ApiTestHost Host => fixture.Host;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static object ViewEvent(string eventId, string guestRef = "browser-1", bool? consent = true) => new
    {
        eventId,
        kind = "VIEW",
        guestRef,
        data = new { productId = "sku-1" },
        consent = new { personalization = consent },
    };

    [Fact]
    public async Task An_event_is_stored_for_the_key_tenant_and_SignalReceived_is_in_the_outbox()
    {
        var (tenantId, key) = await Host.CreateTenantWithKeyAsync("stored", ApiScopes.EventsWrite);
        using var client = Host.ClientWithKey(key);

        using var response = await ApiTestHost.PostEventsAsync(client, ViewEvent("evt-1"));

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var body = await ReadAsync(response);
        body.Accepted.ShouldBe(1);
        body.Results.ShouldHaveSingleItem().Outcome.ShouldBe(EventOutcome.Accepted);

        var signal = (await SignalsAsync(tenantId)).ShouldHaveSingleItem();
        signal.EventId.ShouldBe("evt-1");
        signal.Source.ShouldBe("api");
        (await Host.CountEnvelopesMentioningAsync(signal.Id)).ShouldBe(1, "one SignalReceived for the new signal");

        await using var scope = PostgresFixture.CreateScope(Host.Services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        var link = await db.IdentityLinks.SingleAsync(Ct);
        link.Kind.ShouldBe(IdentityKind.BrowserId);
        link.Value.ShouldBe("browser-1");
        link.GuestId.ShouldBe(signal.GuestId);
    }

    [Fact]
    public async Task A_duplicate_eventId_returns_202_but_creates_no_new_row()
    {
        var (tenantId, key) = await Host.CreateTenantWithKeyAsync("duplicate", ApiScopes.EventsWrite);
        using var client = Host.ClientWithKey(key);

        using var first = await ApiTestHost.PostEventsAsync(client, ViewEvent("evt-dup"));
        using var second = await ApiTestHost.PostEventsAsync(client, ViewEvent("evt-dup"));

        first.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        second.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var repeat = await ReadAsync(second);
        repeat.Duplicates.ShouldBe(1);
        repeat.Results.ShouldHaveSingleItem().Outcome.ShouldBe(EventOutcome.Duplicate);

        var signal = (await SignalsAsync(tenantId)).ShouldHaveSingleItem();
        (await Host.CountEnvelopesMentioningAsync(signal.Id)).ShouldBe(1, "a duplicate publishes nothing");
    }

    [Fact]
    public async Task A_batch_is_stored_in_order_and_a_repeat_inside_the_batch_is_a_duplicate()
    {
        var (tenantId, key) = await Host.CreateTenantWithKeyAsync("batch", ApiScopes.EventsWrite);
        using var client = Host.ClientWithKey(key);

        using var response = await ApiTestHost.PostEventsAsync(client, new object[]
        {
            ViewEvent("b-1", "guest-a"),
            new { eventId = "b-2", kind = "CHAT", guestRef = "guest-a", text = "I wear size 43", consent = new { personalization = true } },
            ViewEvent("b-1", "guest-a"),
            ViewEvent("b-3", "guest-b", consent: false),
        });

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var body = await ReadAsync(response);
        body.Results.Select(r => (r.EventId, r.Outcome)).ShouldBe(
        [
            ("b-1", EventOutcome.Accepted),
            ("b-2", EventOutcome.Accepted),
            ("b-1", EventOutcome.Duplicate),
            ("b-3", EventOutcome.Dropped),
        ]);

        var signals = await SignalsAsync(tenantId);
        signals.Select(s => s.EventId).Order().ShouldBe(["b-1", "b-2"]);
        signals.Select(s => s.GuestId).Distinct().ShouldHaveSingleItem("both events are the same browser id");
    }

    [Fact]
    public async Task An_event_without_consent_is_dropped_and_counted()
    {
        var (tenantId, key) = await Host.CreateTenantWithKeyAsync("no-consent", ApiScopes.EventsWrite);
        using var client = Host.ClientWithKey(key);
        using var dropped = new DroppedCounter(Host.Services.GetRequiredService<IMeterFactory>());

        using var notStated = await ApiTestHost.PostEventsAsync(client, new { eventId = "nc-1", kind = "VIEW", guestRef = "browser-nc" });
        using var refused = await ApiTestHost.PostEventsAsync(client, ViewEvent("nc-2", "browser-nc", consent: false));

        notStated.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        refused.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await ReadAsync(notStated)).Results.ShouldHaveSingleItem().ShouldBe(new EventResult("nc-1", EventOutcome.Dropped, "no_consent"));
        (await ReadAsync(refused)).Results.ShouldHaveSingleItem().Reason.ShouldBe("no_consent");

        dropped.Count("no_consent").ShouldBe(2);
        (await SignalsAsync(tenantId)).ShouldBeEmpty();

        await using var scope = PostgresFixture.CreateScope(Host.Services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        (await db.Guests.CountAsync(Ct)).ShouldBe(0, "nothing about a non-consenting shopper is stored");
        (await db.IdentityLinks.CountAsync(Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task A_wrong_missing_or_revoked_key_returns_401()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant(Guid.CreateVersion7(), "revoked", now);
        var revoked = await Host.AddKeyAsync(tenant, [ApiScopes.EventsWrite], now, revoked: true);

        foreach (var key in new[] { ApiKeys.Generate(), "not-a-key", revoked, null })
        {
            using var client = Host.ClientWithKey(key);
            using var response = await ApiTestHost.PostEventsAsync(client, ViewEvent("evt-401"));
            response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized, $"key '{key}'");
        }

        (await SignalsAsync(tenant.Id)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_bearer_key_is_accepted()
    {
        var (tenantId, key) = await Host.CreateTenantWithKeyAsync("bearer", ApiScopes.EventsWrite);
        using var client = Host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);

        using var response = await ApiTestHost.PostEventsAsync(client, ViewEvent("evt-bearer"));

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await SignalsAsync(tenantId)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_key_without_the_events_write_scope_returns_403()
    {
        var (tenantId, key) = await Host.CreateTenantWithKeyAsync("no-scope");
        using var client = Host.ClientWithKey(key);

        using var response = await ApiTestHost.PostEventsAsync(client, ViewEvent("evt-403"));

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await SignalsAsync(tenantId)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_key_from_another_tenant_cannot_write_to_that_tenant()
    {
        var (tenantA, keyA) = await Host.CreateTenantWithKeyAsync("tenant-a", ApiScopes.EventsWrite);
        var (tenantB, keyB) = await Host.CreateTenantWithKeyAsync("tenant-b", ApiScopes.EventsWrite);
        using var clientA = Host.ClientWithKey(keyA);
        using var clientB = Host.ClientWithKey(keyB);

        // Tenant A's key names tenant B in the body (and as a header); the tenant comes only from the key.
        clientA.DefaultRequestHeaders.Add("X-Tenant-Id", tenantB.ToString());
        using var fromA = await ApiTestHost.PostEventsAsync(clientA, new
        {
            tenantId = tenantB,
            eventId = "shared-id",
            kind = "VIEW",
            guestRef = "same-browser",
            consent = new { personalization = true },
        });
        fromA.StatusCode.ShouldBe(HttpStatusCode.Accepted);

        (await SignalsAsync(tenantA)).ShouldHaveSingleItem().EventId.ShouldBe("shared-id");
        (await SignalsAsync(tenantB)).ShouldBeEmpty("tenant A's key cannot write to tenant B");

        // The same event id and browser id in tenant B are a separate event and a separate guest.
        using var fromB = await ApiTestHost.PostEventsAsync(clientB, ViewEvent("shared-id", "same-browser"));
        (await ReadAsync(fromB)).Results.ShouldHaveSingleItem().Outcome.ShouldBe(EventOutcome.Accepted);
        var signalA = (await SignalsAsync(tenantA)).ShouldHaveSingleItem();
        var signalB = (await SignalsAsync(tenantB)).ShouldHaveSingleItem();
        signalB.GuestId.ShouldNotBe(signalA.GuestId);
    }

    [Fact]
    public async Task Plain_email_addresses_are_never_stored()
    {
        var (tenantId, key) = await Host.CreateTenantWithKeyAsync("privacy", ApiScopes.EventsWrite);
        using var client = Host.ClientWithKey(key);

        using var response = await ApiTestHost.PostEventsAsync(client, new object[]
        {
            new
            {
                eventId = "id-1",
                kind = "IDENTITY",
                guestRef = "browser-p",
                email = "Jane.Doe@Example.com",
                data = new { customerEmail = "jane.doe@example.com", note = "contact jane.doe@example.com", lines = new[] { "x@y.io" } },
                consent = new { personalization = true },
            },
            new { eventId = "chat-1", kind = "CHAT", guestRef = "browser-p", text = "Mail me at jane.doe@example.com please", consent = new { personalization = true } },
        });

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var payloads = (await SignalsAsync(tenantId)).Select(s => s.Payload).ToList();
        payloads.Count.ShouldBe(2);
        foreach (var payload in payloads)
        {
            payload.ShouldNotContain("@", customMessage: payload);
        }

        var hash = EmailHash.Compute("jane.doe@example.com");
        var identity = JsonDocument.Parse(payloads.Single(p => p.Contains("identifiers", StringComparison.Ordinal))).RootElement;
        var identifier = identity.GetProperty("identifiers").EnumerateArray().ShouldHaveSingleItem();
        identifier.GetProperty("provider").GetString().ShouldBe("email");
        identifier.GetProperty("id").GetString().ShouldBe(hash);
        identity.GetProperty("data").GetProperty("customerEmailSha256").GetString().ShouldBe(hash);
        payloads.ShouldContain(p => p.Contains("Mail me at [email] please", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Invalid_events_return_400_and_store_nothing()
    {
        var (tenantId, key) = await Host.CreateTenantWithKeyAsync("invalid", ApiScopes.EventsWrite);
        using var client = Host.ClientWithKey(key);

        using var response = await ApiTestHost.PostEventsAsync(client, new object[]
        {
            ViewEvent("ok-1"),
            new { kind = "VIEW", guestRef = "b" },
            new { eventId = "e-3", kind = "CHAT", guestRef = "b", consent = new { personalization = true } },
            new { eventId = "e-4", kind = "VIEW", guestRef = "someone@example.com" },
        });

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var problem = await response.Content.ReadAsStringAsync(Ct);
        problem.ShouldContain("events[1].eventId");
        problem.ShouldContain("events[2].text");
        problem.ShouldContain("events[3].guestRef");
        (await SignalsAsync(tenantId)).ShouldBeEmpty();

        using var unknownKind = await ApiTestHost.PostEventsAsync(client, new { eventId = "k", kind = "TELEPORT", guestRef = "b" });
        unknownKind.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await unknownKind.Content.ReadAsStringAsync(Ct)).ShouldContain("Unknown kind 'TELEPORT'");

        // An alias of another pack is unknown here: the default tenant is on retail, which has none.
        using var booking = await ApiTestHost.PostEventsAsync(client, new { eventId = "k2", kind = "BOOKING", guestRef = "b", consent = new { personalization = true } });
        booking.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await SignalsAsync(tenantId)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_travel_tenant_may_send_its_packs_event_kind_aliases()
    {
        await using var travel = await ApiTestHost.StartAsync(postgres, new Dictionary<string, string?> { ["Vertical:Pack"] = "travel" });
        var (tenantId, key) = await travel.CreateTenantWithKeyAsync("travel-aliases", ApiScopes.EventsWrite);
        using var client = travel.ClientWithKey(key);
        object Event(string id, string kind) => new { eventId = id, kind, guestRef = "browser-t", consent = new { personalization = true }, data = new { productId = "dst-bali" } };

        using var response = await ApiTestHost.PostEventsAsync(client, new[]
        {
            Event("t-1", "BOOKING"), Event("t-2", "order_checkout"), Event("t-3", "CONFIRM"), Event("t-4", "view"),
        });

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        await using (var scope = PostgresFixture.CreateScope(travel.Services, tenantId))
        {
            var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
            var kinds = await db.Signals.AsNoTracking().OrderBy(s => s.EventId).Select(s => s.Kind).ToListAsync(Ct);
            kinds.ShouldBe([Core.Signals.SignalKind.Order, Core.Signals.SignalKind.Order, Core.Signals.SignalKind.Checkout, Core.Signals.SignalKind.View]);
        }

        using var unknown = await ApiTestHost.PostEventsAsync(client, Event("t-5", "CRUISE"));
        unknown.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await unknown.Content.ReadAsStringAsync(Ct)).ShouldContain("or an alias: BOOKING, CONFIRM, ORDER_CHECKOUT");
    }

    [Fact]
    public async Task Requests_over_the_per_client_limit_get_429()
    {
        await using var limited = await ApiTestHost.StartAsync(postgres, new Dictionary<string, string?>
        {
            ["RateLimiting:Events:TokenLimit"] = "2",
            ["RateLimiting:Events:TokensPerPeriod"] = "1",
            ["RateLimiting:Events:ReplenishmentPeriod"] = "01:00:00",
        });
        var (_, keyA) = await limited.CreateTenantWithKeyAsync("rate-a", ApiScopes.EventsWrite);
        var (_, keyB) = await limited.CreateTenantWithKeyAsync("rate-b", ApiScopes.EventsWrite);
        using var clientA = limited.ClientWithKey(keyA);
        using var clientB = limited.ClientWithKey(keyB);

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 3; i++)
        {
            using var response = await ApiTestHost.PostEventsAsync(clientA, ViewEvent($"r-{i}"));
            statuses.Add(response.StatusCode);
        }

        statuses.ShouldBe([HttpStatusCode.Accepted, HttpStatusCode.Accepted, HttpStatusCode.TooManyRequests]);
        using var other = await ApiTestHost.PostEventsAsync(clientB, ViewEvent("r-b"));
        other.StatusCode.ShouldBe(HttpStatusCode.Accepted, "the limit is per API client");
    }

    [Fact]
    public async Task The_OpenAPI_document_describes_the_events_endpoint()
    {
        using var client = Host.CreateClient();

        var document = await client.GetStringAsync("/openapi/v1.json", Ct);

        document.ShouldContain("/v1/events");
        // kind is a string (a pack may add aliases), so the built-in kinds and the aliases are listed in its description.
        document.ShouldContain("`VIEW`");
        document.ShouldContain("`REVIEW`");
        document.ShouldContain("`BOOKING`");
        document.ShouldContain("X-Api-Key");
        document.ShouldContain("oneOf");
    }

    private static async Task<EventsAcceptedResponse> ReadAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<EventsAcceptedResponse>(Json, Ct))!;

    private async Task<List<Core.Signals.Signal>> SignalsAsync(Guid tenantId)
    {
        await using var scope = PostgresFixture.CreateScope(Host.Services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        return await db.Signals.AsNoTracking().OrderBy(s => s.ReceivedAt).ToListAsync(Ct);
    }

    /// <summary>Counts <c>memorith.events.dropped</c> from this host's meters only.</summary>
    private sealed class DroppedCounter : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly Dictionary<string, long> _counts = new(StringComparer.Ordinal);
        private readonly Lock _gate = new();

        public DroppedCounter(IMeterFactory meterFactory)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == EventsTelemetry.Name
                    && ReferenceEquals(instrument.Meter.Scope, meterFactory)
                    && instrument.Name == EventsTelemetry.DroppedInstrument)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                string? reason = null;
                foreach (var tag in tags)
                {
                    if (tag.Key == "reason")
                    {
                        reason = tag.Value as string;
                    }
                }

                lock (_gate)
                {
                    _counts[reason ?? string.Empty] = _counts.GetValueOrDefault(reason ?? string.Empty) + value;
                }
            });
            _listener.Start();
        }

        public long Count(string reason)
        {
            lock (_gate)
            {
                return _counts.GetValueOrDefault(reason);
            }
        }

        public void Dispose() => _listener.Dispose();
    }
}
