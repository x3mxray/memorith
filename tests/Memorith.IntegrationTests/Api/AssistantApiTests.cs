using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Memorith.Api.Assistant;
using Memorith.Api.Memory;
using Memorith.Core.Access;
using Memorith.Core.Ai;
using Memorith.Core.Guests;
using Memorith.Core.Signals;
using Memorith.Infrastructure.Persistence;
using Memorith.IntegrationTests.Persistence;
using Memorith.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Memorith.IntegrationTests.Api;

/// <summary>One API host and database for the class; each test uses its own tenants, so tests never share rows.</summary>
public sealed class AssistantApiFixture(PostgresFixture postgres) : IAsyncLifetime
{
    public ApiTestHost Host { get; private set; } = null!;

    public async ValueTask InitializeAsync() => Host = await ApiTestHost.StartAsync(
        postgres,
        new Dictionary<string, string?> { ["Vertical:Pack"] = "travel" });

    public async ValueTask DisposeAsync() => await Host.DisposeAsync();
}

/// <summary>
/// <c>POST /v1/assistant/{guestRef}/turns</c> (T4d.5) on the real API host. The Assistant model is the TestKit fake,
/// shared by the class's tests (which run one at a time), so each test counts the requests it adds.
/// </summary>
public sealed class AssistantApiTests(AssistantApiFixture fixture) : IClassFixture<AssistantApiFixture>
{
    private static readonly JsonSerializerOptions Json = CreateJsonOptions();

    private ApiTestHost Host => fixture.Host;

    private FakeChatClient Model => Host.Ai.Chat(AiRole.Assistant);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static object Turn(string turnId, string text = "This summer: me, my husband and two kids. Ideas?", bool? consent = true, string? sessionId = "s-1") => new
    {
        turnId,
        sessionId,
        text,
        consent = new { personalization = consent },
    };

    [Fact]
    public async Task A_turn_is_stored_as_a_CHAT_signal_and_answered_with_the_guests_facts_as_context()
    {
        var (tenantId, client) = await TenantAsync("answered", ApiScopes.AssistantWrite, ApiScopes.MemoryWrite);
        await PostTurnAsync(client, "browser-1", Turn("warm-up", "Hello"), script: """{"reply":"Hi!","facts_used":[]}""");
        var party = await AddFactAsync(client, "browser-1", "travel_party", "family", "Travels as a family of four.");
        var bali = await AddFactAsync(client, "browser-1", "destination", "bali", "Visited Bali in 2025.", predicate: "visited");
        var before = Model.Requests.Count;

        var body = await PostTurnAsync(
            client, "browser-1", Turn("turn-1", "Where should we go? Mail me at anna@example.com"),
            script: """{"reply":"A family beach with a direct flight from Dubai could suit you.","facts_used":[2]}""");

        body.Outcome.ShouldBe(AssistantTurnOutcome.Answered);
        body.TurnId.ShouldBe("turn-1");
        body.Reason.ShouldBeNull();
        body.Reply.ShouldBe("A family beach with a direct flight from Dubai could suit you.");
        var used = body.FactsUsed.ShouldHaveSingleItem();
        used.Id.ShouldBe(party.Id, "F2: facts are listed newest first, so the older party fact is second");
        used.Subject.ShouldBe("travel_party");

        Model.Requests.Count.ShouldBe(before + 1);
        var user = Model.LastRequest.Messages[1].Text;
        user.ShouldContain("F1. Visited Bali in 2025.");
        user.ShouldContain("F2. Travels as a family of four.");
        user.ShouldContain("<shopper_text>\nWhere should we go? Mail me at");
        user.ShouldNotContain("anna@example.com", customMessage: "the model sees the scrubbed text");
        Model.LastRequest.Messages[0].Text.ShouldContain(PromptLibraryFragment("assistant.travel.v1"));
        bali.Id.ShouldNotBe(party.Id);

        var signal = (await SignalsAsync(tenantId)).Single(s => s.EventId == "assistant:turn-1");
        signal.Kind.ShouldBe(SignalKind.Chat);
        signal.Source.ShouldBe("api");
        var payload = JsonDocument.Parse(signal.Payload).RootElement;
        payload.GetProperty("text").GetString()!.ShouldStartWith("Where should we go? Mail me at ");
        payload.GetProperty("text").GetString()!.ShouldNotContain("anna@example.com");
        payload.GetProperty("sessionId").GetString().ShouldBe("s-1");
        (await Host.CountEnvelopesMentioningAsync(signal.Id)).ShouldBe(1, "one SignalReceived, so the turn follows the memory path");
        (await SignalsAsync(tenantId)).ShouldNotContain(s => s.Payload.Contains("direct flight from Dubai"), "the reply is never stored");
    }

    [Fact]
    public async Task Without_consent_nothing_is_stored_and_no_model_is_called()
    {
        var (tenantId, client) = await TenantAsync("no-consent", ApiScopes.AssistantWrite);
        var before = Model.Requests.Count;

        var body = await PostTurnAsync(client, "browser-1", Turn("turn-1", consent: false));

        body.Outcome.ShouldBe(AssistantTurnOutcome.Dropped);
        body.Reason.ShouldBe("no_consent");
        body.Reply.ShouldBeNull();
        body.FactsUsed.ShouldBeEmpty();
        Model.Requests.Count.ShouldBe(before);
        (await SignalsAsync(tenantId)).ShouldBeEmpty();
        await using var scope = PostgresFixture.CreateScope(Host.Services, tenantId);
        (await scope.ServiceProvider.GetRequiredService<MemorithDbContext>().Guests.CountAsync(Ct)).ShouldBe(0, "not even the guest is created");
    }

    [Fact]
    public async Task A_repeated_turnId_neither_stores_twice_nor_calls_the_model_twice()
    {
        var (tenantId, client) = await TenantAsync("duplicate", ApiScopes.AssistantWrite);
        var before = Model.Requests.Count;

        var first = await PostTurnAsync(client, "browser-1", Turn("turn-1"), script: """{"reply":"Lovely!","facts_used":[]}""");
        var second = await PostTurnAsync(client, "browser-1", Turn("turn-1"));

        first.Outcome.ShouldBe(AssistantTurnOutcome.Answered);
        second.Outcome.ShouldBe(AssistantTurnOutcome.Duplicate);
        second.Reply.ShouldBeNull();
        Model.Requests.Count.ShouldBe(before + 1);
        (await SignalsAsync(tenantId)).ShouldHaveSingleItem().EventId.ShouldBe("assistant:turn-1");
    }

    [Fact]
    public async Task A_turnId_never_collides_with_an_event_id()
    {
        var (tenantId, key) = await Host.CreateTenantWithKeyAsync("namespace", ApiScopes.AssistantWrite, ApiScopes.EventsWrite);
        using var client = Host.ClientWithKey(key);
        using (var posted = await ApiTestHost.PostEventsAsync(client, new { eventId = "same-id", kind = "VIEW", guestRef = "browser-1", consent = new { personalization = true } }))
        {
            posted.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        }

        var body = await PostTurnAsync(client, "browser-1", Turn("same-id"), script: """{"reply":"Sure.","facts_used":[]}""");

        body.Outcome.ShouldBe(AssistantTurnOutcome.Answered);
        (await SignalsAsync(tenantId)).Select(s => s.EventId).Order().ShouldBe(["assistant:same-id", "same-id"]);
    }

    [Fact]
    public async Task When_the_budget_is_used_up_the_message_is_stored_and_the_fallback_is_returned()
    {
        var (tenantId, client) = await TenantAsync("budget", ApiScopes.AssistantWrite);
        Model.Throw(new BudgetExceededException(tenantId.ToString(), DateOnly.FromDateTime(DateTime.UtcNow), 10, 5));

        var body = await PostTurnAsync(client, "browser-1", Turn("turn-1"));

        body.Outcome.ShouldBe(AssistantTurnOutcome.Fallback);
        body.Reason.ShouldBe("budget_exceeded");
        body.Reply.ShouldBe(new AssistantOptions().FallbackReply);
        body.FactsUsed.ShouldBeEmpty();
        var signal = (await SignalsAsync(tenantId)).ShouldHaveSingleItem();
        (await Host.CountEnvelopesMentioningAsync(signal.Id)).ShouldBe(1, "the message still follows the memory path");
    }

    [Theory]
    [InlineData("not json", "invalid_output")]
    [InlineData(null, "ai_unavailable")]
    public async Task An_unusable_answer_or_a_failing_provider_gives_the_fallback(string? answer, string reason)
    {
        var (tenantId, client) = await TenantAsync("fallback-" + reason, ApiScopes.AssistantWrite);
        if (answer is null)
        {
            Model.Throw(new HttpRequestException("provider down"));
        }
        else
        {
            Model.Respond(answer);
        }

        var body = await PostTurnAsync(client, "browser-1", Turn("turn-1"));

        body.Outcome.ShouldBe(AssistantTurnOutcome.Fallback);
        body.Reason.ShouldBe(reason);
        body.Reply.ShouldNotBeNullOrWhiteSpace();
        (await SignalsAsync(tenantId)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task An_erased_guest_gets_no_reply_and_nothing_is_stored()
    {
        var (tenantId, client) = await TenantAsync("erased", ApiScopes.AssistantWrite);
        var now = DateTimeOffset.UtcNow;
        var guest = new Guest(Guid.CreateVersion7(), tenantId, now);
        guest.BeginErasure();
        await using (var scope = PostgresFixture.CreateScope(Host.Services, tenantId))
        {
            var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
            db.Guests.Add(guest);
            db.IdentityLinks.Add(new IdentityLink(Guid.CreateVersion7(), tenantId, guest.Id, IdentityKind.BrowserId, "browser-1", now));
            await db.SaveChangesAsync(Ct);
        }

        var before = Model.Requests.Count;

        var body = await PostTurnAsync(client, "browser-1", Turn("turn-1"));

        body.Outcome.ShouldBe(AssistantTurnOutcome.Dropped);
        body.Reason.ShouldBe("guest_erased");
        Model.Requests.Count.ShouldBe(before);
        (await SignalsAsync(tenantId)).ShouldBeEmpty();
    }

    [Fact]
    public async Task The_scope_is_required_and_bad_requests_are_400()
    {
        var (_, withoutScope) = await TenantAsync("scope", ApiScopes.EventsWrite);
        using (var forbidden = await withoutScope.PostAsJsonAsync("/v1/assistant/browser-1/turns", Turn("t"), Ct))
        {
            forbidden.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        }

        using (var anonymous = await Host.ClientWithKey(null).PostAsJsonAsync("/v1/assistant/browser-1/turns", Turn("t"), Ct))
        {
            anonymous.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }

        var (_, client) = await TenantAsync("invalid", ApiScopes.AssistantWrite);
        var before = Model.Requests.Count;
        using var invalid = await client.PostAsJsonAsync(
            "/v1/assistant/anna@example.com/turns?guestRefKind=loyaltyCard", new { turnId = new string('x', 300), text = " " }, Ct);

        invalid.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var problem = await invalid.Content.ReadAsStringAsync(Ct);
        problem.ShouldContain("turnId");
        problem.ShouldContain("text");
        problem.ShouldContain("guestRef");
        problem.ShouldContain("guestRefKind");
        Model.Requests.Count.ShouldBe(before);
    }

    private static string PromptLibraryFragment(string name) => Memorith.Infrastructure.Ai.PromptLibrary.GetFragment(name);

    private async Task<AssistantTurnResponse> PostTurnAsync(HttpClient client, string guestRef, object turn, string? script = null)
    {
        if (script is not null)
        {
            Model.Respond(script);
        }

        using var response = await client.PostAsJsonAsync($"/v1/assistant/{guestRef}/turns", turn, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<AssistantTurnResponse>(Json, Ct))!;
    }

    private static async Task<FactResponse> AddFactAsync(HttpClient client, string guestRef, string subject, string value, string text, string predicate = "is")
    {
        using var response = await client.PostAsJsonAsync(
            $"/v1/guests/{guestRef}/facts",
            new { type = "attribute", subject, predicate, value, text, consent = new { personalization = true } },
            Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<FactResponse>(Json, Ct))!;
    }

    private async Task<(Guid TenantId, HttpClient Client)> TenantAsync(string name, params string[] scopes)
    {
        var (tenantId, key) = await Host.CreateTenantWithKeyAsync(name, scopes);
        return (tenantId, Host.ClientWithKey(key));
    }

    private async Task<List<Signal>> SignalsAsync(Guid tenantId)
    {
        await using var scope = PostgresFixture.CreateScope(Host.Services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        return await db.Signals.AsNoTracking().OrderBy(s => s.ReceivedAt).ToListAsync(Ct);
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower));
        return options;
    }
}
