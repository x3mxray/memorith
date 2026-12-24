using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Memorith.Api.Assistant;
using Memorith.Api.Erasure;
using Memorith.Api.Recommendations;
using Memorith.Connectors.Catalog.Json;
using Memorith.Core.Access;
using Memorith.Core.Ai;
using Memorith.Core.Cdp;
using Memorith.Core.Guests;
using Memorith.Core.Memory;
using Memorith.Core.Signals;
using Memorith.Infrastructure.Caching;
using Memorith.Infrastructure.Catalog;
using Memorith.Infrastructure.Cdp;
using Memorith.Infrastructure.Erasure;
using Memorith.Infrastructure.Extraction;
using Memorith.Infrastructure.Ingestion;
using Memorith.Infrastructure.Insights;
using Memorith.Infrastructure.Messaging;
using Memorith.Infrastructure.Persistence;
using Memorith.Infrastructure.Profiles;
using Memorith.Infrastructure.Recommendations;
using Memorith.IntegrationTests.Api;
using Memorith.IntegrationTests.Caching;
using Memorith.IntegrationTests.Cdp;
using Memorith.IntegrationTests.Persistence;
using Memorith.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;

namespace Memorith.IntegrationTests.Scenarios;

/// <summary>
/// A persona from <c>samples/verticals/{pack}/personas/*.json</c> (T4d.4): the turns a visitor types in the consultant
/// chat, with the Extraction model's output for each (scripted on the fake) and the Assistant's reply.
/// </summary>
internal sealed record Persona(string Name, string Pack, string GuestRef, string SessionId, IReadOnlyList<PersonaTurn> Turns)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The demo login's email, if the persona logs in.</summary>
    public string? Email { get; init; }

    /// <summary>Another device the persona uses (its own browser id and session), if any.</summary>
    public PersonaDevice? SecondDevice { get; init; }

    public static Persona Load(string pack, string name) =>
        JsonSerializer.Deserialize<Persona>(File.ReadAllText(Path.Combine(ScenarioTestHost.Samples, "verticals", pack, "personas", name + ".json")), Json)
        ?? throw new InvalidOperationException($"Persona {pack}/{name} is empty.");

    public PersonaTurn Act(int act) => Turns.Single(t => t.Act == act);

    /// <summary>The same persona on <see cref="SecondDevice"/>: its browser id and session instead of the first device's.</summary>
    public Persona OnSecondDevice()
    {
        var device = SecondDevice ?? throw new InvalidOperationException($"Persona {Name} has no second device.");
        return this with { GuestRef = device.GuestRef, SessionId = device.SessionId };
    }
}

/// <summary>A device of a <see cref="Persona"/>: the Cloud SDK browser id it sends and its session.</summary>
internal sealed record PersonaDevice(string GuestRef, string SessionId);

/// <summary>One chat turn of a <see cref="Persona"/>.</summary>
internal sealed record PersonaTurn(int Act, string TurnId, string Text, string Reply, JsonElement Extraction);

/// <summary>
/// One tenant run end to end, as deployed: the real Memorith.Api (<see cref="ApiTestHost"/>: assistant turns,
/// recommendations, erasure) and a Workers-like host with the Ingestion, Extraction, profile update, session warm-up and
/// CdpSync roles, erasure and the catalog sync, on one database and one Wolverine transport. Both read the same tenant settings
/// file (<c>samples/verticals/{pack}/appsettings.{pack}.json</c>); models are the TestKit fakes and the CDP sink is
/// <see cref="RecordingTraitSink"/>, so nothing leaves the process.
/// </summary>
internal sealed class ScenarioTestHost : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = CreateJsonOptions();

    private ScenarioTestHost(IHost workers, ApiTestHost api, FakeAiRoleResolver workersAi, RecordingTraitSink sink)
    {
        Workers = workers;
        Api = api;
        WorkersAi = workersAi;
        Sink = sink;
    }

    public static string Samples => Path.Combine(AppContext.BaseDirectory, "samples");

    public IHost Workers { get; }

    public ApiTestHost Api { get; }

    /// <summary>The Workers' models: Extraction is scripted per turn; embeddings are the deterministic fake.</summary>
    public FakeAiRoleResolver WorkersAi { get; }

    public RecordingTraitSink Sink { get; }

    public Guid TenantId { get; private set; }

    public HttpClient Client { get; private set; } = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Starts both hosts with <paramref name="settingsFile"/> (relative to <c>samples/verticals</c>), creates a tenant
    /// with an API key for the head's scopes and syncs the tenant's catalog from the file's JSON feed.
    /// </summary>
    public static async Task<ScenarioTestHost> StartAsync(PostgresFixture postgres, string settingsFile, IDictionary<string, string?>? overrides = null)
    {
        var connectionString = await CacheTestHost.CreateMigratedDatabaseAsync(postgres);
        var settings = TenantSettings(settingsFile);
        foreach (var (key, value) in overrides ?? new Dictionary<string, string?>())
        {
            settings[key] = value;
        }

        var workersAi = new FakeAiRoleResolver();
        var sink = new RecordingTraitSink();
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            DisableDefaults = true,
            ApplicationName = typeof(ScenarioTestHost).Assembly.GetName().Name,
        });

        var configuration = new Dictionary<string, string?>
        {
            ["ConnectionStrings:memorith"] = connectionString,
            ["Messaging:Transport"] = "postgres",
            ["Messaging:Partitions"] = "4",
            ["Cache:L2"] = "postgres",
            ["Cache:Postgres:CleanupEnabled"] = "false",
            ["Memory:Expiry:Enabled"] = "false",
            ["Ingestion:Batch:TimerInterval"] = "00:00:00.200",
            ["Recommendation:Profile:TimerInterval"] = "00:00:00.200",

            // The CdpSync role runs when the tenant's settings name a sink (in a deployment it is switched on together
            // with the sink's secrets, such as Cdp:Events:ContextId).
            ["Cdp:Sync:Enabled"] = settings.ContainsKey("Cdp:Sinks:0") ? "true" : "false",
            ["Cdp:Sync:TimerInterval"] = "00:00:00.200",
            ["Erasure:TimerInterval"] = "00:00:00.200",
            ["Erasure:Cdp:RetryDelay"] = "00:00:00.300",
            ["Erasure:Cdp:MaxRetryDelay"] = "00:00:01",
        };
        foreach (var (key, value) in settings)
        {
            configuration[key] = value;
        }

        builder.Configuration.AddInMemoryCollection(configuration);
        builder.Services.AddLogging();

        // Registered before the roles, so AddMemorithAi's TryAdd keeps the fake; the sink stands in for CDP.
        builder.Services.AddSingleton<IAiRoleResolver>(workersAi);
        builder.Services.AddSingleton<ICdpTraitSink>(sink);

        // The Workers' registrations (src/Memorith.Workers/Program.cs), minus the scheduled jobs.
        builder.AddMemorithPersistence(retryOnFailure: false);
        builder.AddMemorithCaching();
        builder.AddMemorithIngestion();
        builder.AddMemorithExtraction();
        builder.AddMemorithGuestProfiles();
        builder.AddMemorithSessionWarmUp();
        if (CdpSyncExtensions.IsCdpSyncEnabled(builder.Configuration))
        {
            builder.AddMemorithCdpSync();
        }

        builder.AddMemorithInsightsRecorder();
        builder.AddMemorithErasure();
        builder.Services.AddJsonCatalogSource(builder.Configuration.GetSection("Catalog"));
        builder.Services.AddMemorithCatalogSync(builder.Configuration, scheduled: false);
        builder.AddMemorithMessaging(MessagingRole.Processor, opts =>
        {
            opts.ApplicationAssembly = typeof(ScenarioTestHost).Assembly;
            opts.Discovery.DisableConventionalDiscovery();
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Durability.FirstHealthCheckExecution = TimeSpan.FromMilliseconds(100);
            opts.Durability.HealthCheckPollingTime = TimeSpan.FromSeconds(1);
            opts.Durability.CheckAssignmentPeriod = TimeSpan.FromSeconds(1);
            opts.Durability.ScheduledJobFirstExecution = TimeSpan.FromMilliseconds(100);
            opts.Durability.ScheduledJobPollingTime = TimeSpan.FromMilliseconds(250);
        });

        var workers = builder.Build();
        await workers.StartAsync(Ct);
        var api = ApiTestHost.Start(connectionString, settings);
        var host = new ScenarioTestHost(workers, api, workersAi, sink);
        await host.CreateTenantAsync(settings["Vertical:Pack"] ?? "tenant");
        return host;
    }

    /// <summary>
    /// A tenant settings file flattened into configuration keys. <c>Catalog:Json:Path</c> is relative to
    /// <c>src/Memorith.Workers</c> there (the Workers' content root); it is resolved against the copied samples.
    /// </summary>
    public static Dictionary<string, string?> TenantSettings(string settingsFile)
    {
        var settings = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(Samples, "verticals", settingsFile))
            .Build()
            .AsEnumerable()
            .Where(kv => kv.Value is not null)
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        if (settings.TryGetValue("Catalog:Json:Path", out var feed) && feed is not null)
        {
            settings["Catalog:Json:Path"] = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "src", "Memorith.Workers", feed));
        }

        return settings;
    }

    private async Task CreateTenantAsync(string name)
    {
        var (tenantId, key) = await Api.CreateTenantWithKeyAsync(
            name + "-" + Guid.NewGuid().ToString("N")[..6],
            ApiScopes.EventsWrite, ApiScopes.AssistantWrite, ApiScopes.MemoryRead, ApiScopes.RecommendationsRead, ApiScopes.GuestsErase);
        TenantId = tenantId;
        Client = Api.ClientWithKey(key);

        // The retail sample holds deliberately broken records (for the mapper's tests); TravelCatalogSyncTests checks the
        // travel fixture's counts.
        var result = await Workers.Services.GetRequiredService<CatalogSync>().SyncAsync(tenantId, Ct);
        result.Created.ShouldBeGreaterThan(0);
    }

    /// <summary>
    /// Plays one turn the way the head does (<c>POST /v1/assistant/{guestRef}/turns</c> with consent), with the
    /// Extraction and Assistant fakes scripted from the persona, and waits until the profile built from the turn's
    /// facts is committed (the CDP sync shares its transaction). A profile rebuilt meanwhile for another reason (behaviour
    /// crossing a threshold) doesn't count: it waits for the turn's fact changes and a profile rebuilt after the last one.
    /// </summary>
    public async Task<AssistantTurnResponse> PlayAsync(Persona persona, PersonaTurn turn)
    {
        var auditsBefore = await GuestIdAsync(persona.GuestRef) is null ? 0 : (await AuditsAsync(persona.GuestRef)).Count;
        WorkersAi.Chat(AiRole.Extraction).Respond(turn.Extraction.GetRawText());
        Api.Ai.Chat(AiRole.Assistant).Respond(JsonSerializer.Serialize(new { reply = turn.Reply, facts_used = Array.Empty<int>() }));

        using var response = await Client.PostAsJsonAsync(
            $"/v1/assistant/{persona.GuestRef}/turns",
            new { turnId = turn.TurnId, sessionId = persona.SessionId, text = turn.Text, consent = new { personalization = true } },
            Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var body = (await response.Content.ReadFromJsonAsync<AssistantTurnResponse>(Json, Ct))!;
        body.Outcome.ShouldBe(AssistantTurnOutcome.Answered, body.Reason);
        body.Reply.ShouldBe(turn.Reply);

        await WaitForAsync(
            async () =>
            {
                if (await GuestIdAsync(persona.GuestRef) is not { } guestId)
                {
                    return false;
                }

                await using var scope = PostgresFixture.CreateScope(Workers.Services, TenantId);
                var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
                var audits = await db.FactAudits.AsNoTracking().Where(a => a.GuestId == guestId).Select(a => a.At).ToListAsync(Ct);
                if (audits.Count <= auditsBefore)
                {
                    return false;
                }

                var profileUpdatedAt = await db.GuestProfiles.AsNoTracking()
                    .Where(p => p.GuestId == guestId).Select(p => (DateTimeOffset?)p.UpdatedAt).SingleOrDefaultAsync(Ct);
                return profileUpdatedAt >= audits.Max();
            },
            $"the profile of {persona.GuestRef} after act {turn.Act}");
        return body;
    }

    /// <summary>
    /// Sends a VIEW event per item (<c>POST /v1/events</c> with consent), as the head forwards page views, and waits
    /// until ingestion has folded every one into the behaviour aggregates. The profile picks them up on its next
    /// rebuild: when a score crosses its threshold, or on the next <c>MemoryChanged</c> (a chat turn).
    /// </summary>
    public async Task ViewAsync(Persona persona, params string[] skus)
    {
        var now = DateTimeOffset.UtcNow;
        var events = skus.Select((sku, i) => new
        {
            eventId = $"{persona.GuestRef}:view:{i}:{sku}",
            kind = "VIEW",
            guestRef = persona.GuestRef,
            occurredAt = now.AddSeconds(i - skus.Length),
            sessionId = persona.SessionId,
            data = new { sku },
            consent = new { personalization = true },
        }).ToArray();

        using var response = await Client.PostAsJsonAsync("/v1/events", events, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync(Ct));

        await WaitForAsync(
            async () =>
            {
                if (await GuestIdAsync(persona.GuestRef) is not { } guestId)
                {
                    return false;
                }

                await using var scope = PostgresFixture.CreateScope(Workers.Services, TenantId);
                var processed = await scope.ServiceProvider.GetRequiredService<MemorithDbContext>().Signals.AsNoTracking()
                    .CountAsync(s => s.GuestId == guestId && s.Kind == SignalKind.View && s.ProcessedAt != null, Ct);
                return processed == skus.Length;
            },
            $"{skus.Length} views of {persona.GuestRef} to be ingested");
    }

    /// <summary>
    /// The demo login on the persona's device: an IDENTITY event with the persona's email in Cloud SDK's identifiers shape
    /// (<c>POST /v1/events</c>, hashed at intake). Waits until ingestion has handled it, which links the email to the
    /// device's guest or, when another guest already holds it, merges the device's guest into that one first (the merge
    /// runs in the target's partition before the forwarded signal). Returns the guest the signal ended up with.
    /// </summary>
    public async Task<Guid> LoginAsync(Persona persona)
    {
        var email = persona.Email.ShouldNotBeNull($"persona {persona.Name} has no login email");
        var eventId = $"{persona.GuestRef}:login";
        using var response = await Client.PostAsJsonAsync(
            "/v1/events",
            new
            {
                eventId,
                kind = "IDENTITY",
                guestRef = persona.GuestRef,
                sessionId = persona.SessionId,
                identifiers = new[] { new { provider = "email", id = email } },
                consent = new { personalization = true },
            },
            Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync(Ct));

        Guid guestId = default;
        await WaitForAsync(
            async () =>
            {
                await using var scope = PostgresFixture.CreateScope(Workers.Services, TenantId);
                var signal = await scope.ServiceProvider.GetRequiredService<MemorithDbContext>().Signals.AsNoTracking()
                    .Where(s => s.EventId == eventId)
                    .Select(s => new { s.GuestId, s.ProcessedAt })
                    .SingleOrDefaultAsync(Ct);
                if (signal?.ProcessedAt is null)
                {
                    return false;
                }

                guestId = signal.GuestId;
                return true;
            },
            $"the login of {persona.GuestRef}");
        return guestId;
    }

    /// <summary><c>GET /v1/recommendations/{guestRef}</c>, as the head's server-side read.</summary>
    public async Task<RecommendationsResponse> RecommendAsync(Persona persona, string slot, string? context = null, int limit = 10)
    {
        var url = $"/v1/recommendations/{persona.GuestRef}?slot={slot}&limit={limit}" + (context is null ? string.Empty : $"&context={context}");
        using var response = await Client.GetAsync(url, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<RecommendationsResponse>(Json, Ct))!;
    }

    public async Task<Guid?> GuestIdAsync(string guestRef)
    {
        await using var scope = PostgresFixture.CreateScope(Workers.Services, TenantId);
        return await scope.ServiceProvider.GetRequiredService<MemorithDbContext>().IdentityLinks.AsNoTracking()
            .Where(l => l.Kind == IdentityKind.BrowserId && l.Value == guestRef)
            .Select(l => (Guid?)l.GuestId)
            .SingleOrDefaultAsync(Ct);
    }

    /// <summary>Every fact of the guest, oldest first (any status).</summary>
    public async Task<List<MemoryFact>> FactsAsync(string guestRef)
    {
        var guestId = (await GuestIdAsync(guestRef)).ShouldNotBeNull();
        await using var scope = PostgresFixture.CreateScope(Workers.Services, TenantId);
        return await scope.ServiceProvider.GetRequiredService<MemorithDbContext>().MemoryFacts.AsNoTracking()
            .Where(f => f.GuestId == guestId).OrderBy(f => f.CreatedAt).ToListAsync(Ct);
    }

    public async Task<List<FactAudit>> AuditsAsync(string guestRef)
    {
        var guestId = (await GuestIdAsync(guestRef)).ShouldNotBeNull();
        await using var scope = PostgresFixture.CreateScope(Workers.Services, TenantId);
        return await scope.ServiceProvider.GetRequiredService<MemorithDbContext>().FactAudits.AsNoTracking()
            .Where(a => a.GuestId == guestId).OrderBy(a => a.At).ThenBy(a => a.Id).ToListAsync(Ct);
    }

    /// <summary>The trait snapshot the CdpSync role last wrote for the guest (its <c>cdp_sync_state</c> row).</summary>
    public async Task<CdpSyncState?> CdpStateAsync(string guestRef)
    {
        var guestId = await GuestIdAsync(guestRef);
        if (guestId is null)
        {
            return null;
        }

        await using var scope = PostgresFixture.CreateScope(Workers.Services, TenantId);
        return await scope.ServiceProvider.GetRequiredService<MemorithDbContext>().CdpSyncStates.AsNoTracking()
            .SingleOrDefaultAsync(s => s.GuestId == guestId, Ct);
    }

    /// <summary><c>POST /v1/guests/{guestRef}/erase</c>, as a data-subject-request process or the demo reset does.</summary>
    public async Task<ErasureResponse> EraseAsync(string guestRef)
    {
        using var response = await Client.PostAsync($"/v1/guests/{guestRef}/erase", content: null, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync(Ct));
        var body = (await response.Content.ReadFromJsonAsync<ErasureResponse>(Json, Ct))!;
        response.Headers.Location!.ToString().ShouldBe(body.StatusUrl);
        return body;
    }

    /// <summary>Polls the erasure's status URL until <paramref name="condition"/> holds.</summary>
    public async Task<ErasureResponse> WaitForErasureAsync(ErasureResponse erasure, Func<ErasureResponse, bool> condition)
    {
        ErasureResponse? last = null;
        await WaitForAsync(
            async () =>
            {
                last = await Client.GetFromJsonAsync<ErasureResponse>(erasure.StatusUrl, Json, Ct);
                return last is not null && condition(last);
            },
            $"erasure {erasure.ErasureId}");
        return last!;
    }

    /// <summary>The erasure's row (the tombstone once completed).</summary>
    public async Task<ErasureRequest> ErasureRequestAsync(Guid erasureId)
    {
        await using var scope = PostgresFixture.CreateScope(Workers.Services, TenantId);
        return await scope.ServiceProvider.GetRequiredService<MemorithDbContext>().ErasureRequests.AsNoTracking().SingleAsync(r => r.Id == erasureId, Ct);
    }

    /// <summary>The sink's writes for the guest, in order.</summary>
    public async Task<IReadOnlyList<CdpTraitWrite>> TraitWritesAsync(string guestRef)
    {
        var guestId = await GuestIdAsync(guestRef);
        return [.. Sink.Writes.Where(w => w.GuestId == guestId)];
    }


    private static async Task WaitForAsync(Func<Task<bool>> condition, string what)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
        while (!await condition())
        {
            if (DateTimeOffset.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting for {what}.");
            }

            await Task.Delay(100, Ct);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Client?.Dispose();
        await Api.DisposeAsync();
        await Workers.StopAsync(CancellationToken.None);
        Workers.Dispose();
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower));
        return options;
    }
}
