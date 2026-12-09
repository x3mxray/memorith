using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Memorith.Core.Guests;
using Memorith.Core.Messages;
using Memorith.Core.Signals;
using Memorith.Core.Tenancy;
using Memorith.Infrastructure.Ingestion;
using Memorith.Infrastructure.Messaging;
using Memorith.Infrastructure.Persistence;
using Memorith.IntegrationTests.Caching;
using Memorith.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;

namespace Memorith.IntegrationTests.Ingestion;

/// <summary>Records the messages the Ingestion Worker publishes (one instance per test host).</summary>
public sealed class IngestionProbe
{
    private readonly ConcurrentQueue<object> _messages = new();
    private readonly SemaphoreSlim _changed = new(0);

    public IReadOnlyList<T> Of<T>() => [.. _messages.OfType<T>()];

    public void Record(object message)
    {
        _messages.Enqueue(message);
        _changed.Release();
    }

    /// <summary>Waits (event driven) until a message of type <typeparamref name="T"/> matching <paramref name="match"/> arrives.</summary>
    public async Task<T> WaitForAsync<T>(Func<T, bool> match, string what, TimeSpan? timeout = null)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(timeout ?? TimeSpan.FromSeconds(60));
        while (true)
        {
            if (_messages.OfType<T>().FirstOrDefault(match) is { } found)
            {
                return found;
            }

            try
            {
                await _changed.WaitAsync(cts.Token);
            }
            catch (OperationCanceledException) when (!TestContext.Current.CancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"Timed out waiting for: {what}");
            }
        }
    }
}

/// <summary>Stand-ins for the downstream consumers (Recommendation Builder, Extraction Worker, CDP sync).</summary>
public static class IngestionProbeHandler
{
    public static void Handle(SessionStarted message, IngestionProbe probe) => probe.Record(message);

    public static void Handle(ExtractionBatchReady message, IngestionProbe probe) => probe.Record(message);

    public static void Handle(MemoryChanged message, IngestionProbe probe) => probe.Record(message);

    public static void Handle(IdentityLinked message, IngestionProbe probe) => probe.Record(message);
}

/// <summary>
/// A Workers-like host: persistence (through the same Aspire-enriched registration as Memorith.Workers),
/// messaging as a processor, the Ingestion role and the probe handlers.
/// </summary>
internal sealed class IngestionTestHost : IAsyncDisposable
{
    private IngestionTestHost(IHost host, IngestionProbe probe, string connectionString)
    {
        Host = host;
        Probe = probe;
        ConnectionString = connectionString;
    }

    public IHost Host { get; }

    public IngestionProbe Probe { get; }

    public string ConnectionString { get; }

    public IServiceProvider Services => Host.Services;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<IngestionTestHost> StartAsync(PostgresFixture postgres, IDictionary<string, string?>? settings = null)
    {
        var connectionString = await CacheTestHost.CreateMigratedDatabaseAsync(postgres);
        var probe = new IngestionProbe();
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            DisableDefaults = true,
            ApplicationName = typeof(IngestionTestHost).Assembly.GetName().Name,
        });

        var configuration = new Dictionary<string, string?>
        {
            ["ConnectionStrings:memorith"] = connectionString,
            ["Messaging:Transport"] = "postgres",
            ["Messaging:Partitions"] = "4",
            ["Memory:Expiry:Enabled"] = "false",
            ["Ingestion:SessionInactivityGap"] = "01:00:00",
            ["Ingestion:Batch:MaxSignals"] = "10",
            ["Ingestion:Batch:MaxAge"] = "01:00:00",
            ["Ingestion:Batch:TimerInterval"] = "00:00:00.200",
            ["Ingestion:Batch:TimerRetryDelay"] = "00:00:01",
        };
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
        {
            configuration[key] = value;
        }

        builder.Configuration.AddInMemoryCollection(configuration);
        builder.Services.AddLogging();
        builder.Services.AddSingleton(probe);

        // Workers' persistence registration as-is (Aspire enrichment, no EF retrying strategy), so the handlers run with the
        // same DbContext configuration and execution strategy as in production.
        builder.AddMemorithPersistence(retryOnFailure: false);
        builder.AddMemorithIngestion();
        builder.AddMemorithMessaging(MessagingRole.Processor, opts =>
        {
            opts.ApplicationAssembly = typeof(IngestionTestHost).Assembly;
            opts.Discovery.DisableConventionalDiscovery();
            opts.Discovery.IncludeType(typeof(IngestionProbeHandler));
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Durability.FirstHealthCheckExecution = TimeSpan.FromMilliseconds(100);
            opts.Durability.HealthCheckPollingTime = TimeSpan.FromSeconds(1);
            opts.Durability.CheckAssignmentPeriod = TimeSpan.FromSeconds(1);
        });

        var host = builder.Build();
        await host.StartAsync(Ct);
        return new IngestionTestHost(host, probe, connectionString);
    }

    public async ValueTask DisposeAsync()
    {
        await Host.StopAsync(CancellationToken.None);
        Host.Dispose();
    }

    public async Task<Guid> SeedTenantAsync(string name)
    {
        var tenant = new Tenant(Guid.CreateVersion7(), name, DateTimeOffset.UtcNow);
        await using var scope = PostgresFixture.CreateScope(Services, tenant.Id);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync(Ct);
        return tenant.Id;
    }

    /// <summary>A guest with a browser id (as intake creates it), plus any further identities.</summary>
    public async Task<Guid> SeedGuestAsync(Guid tenantId, params (IdentityKind Kind, string Value)[] extra)
    {
        var now = DateTimeOffset.UtcNow;
        var guest = new Guest(Guid.CreateVersion7(), tenantId, now);
        await using var scope = PostgresFixture.CreateScope(Services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        db.Guests.Add(guest);
        db.IdentityLinks.Add(new IdentityLink(Guid.CreateVersion7(), tenantId, guest.Id, IdentityKind.BrowserId, "browser-" + guest.Id.ToString("N"), now));
        foreach (var (kind, value) in extra)
        {
            db.IdentityLinks.Add(new IdentityLink(Guid.CreateVersion7(), tenantId, guest.Id, kind, value, now));
        }

        await db.SaveChangesAsync(Ct);
        return guest.Id;
    }

    /// <summary>
    /// Stores a signal and publishes <see cref="SignalReceived"/> in one transaction, as intake does. The payload
    /// has intake's shape: <c>{"data":...,"text":...,"sessionId":...,"identifiers":[{"provider","id"}]}</c>, ids in their
    /// stored form; <paramref name="emailSha256"/> is shorthand for the identifier of provider <c>email</c>.
    /// </summary>
    public async Task<SignalReceived> SendAsync(
        Guid tenantId,
        Guid guestId,
        SignalKind kind,
        DateTimeOffset? occurredAt = null,
        string? text = null,
        JsonObject? data = null,
        string? emailSha256 = null,
        string? sessionId = null,
        IReadOnlyList<(string Provider, string Id)>? identifiers = null)
    {
        var payload = new JsonObject();
        if (data is not null)
        {
            payload["data"] = data;
        }

        if (text is not null)
        {
            payload["text"] = text;
        }

        if (sessionId is not null)
        {
            payload["sessionId"] = sessionId;
        }

        var all = (identifiers ?? []).ToList();
        if (emailSha256 is not null)
        {
            all.Insert(0, ("email", emailSha256));
        }

        if (all.Count > 0)
        {
            payload["identifiers"] = new JsonArray([.. all.Select(i => (JsonNode)new JsonObject { ["provider"] = i.Provider, ["id"] = i.Id })]);
        }

        var now = DateTimeOffset.UtcNow;
        var signal = new Signal(Guid.CreateVersion7(), tenantId, guestId, kind, "evt-" + Guid.NewGuid().ToString("N"), "api",
            payload.ToJsonString(), occurredAt ?? now, now);

        var message = new SignalReceived(tenantId, guestId, signal.Id, signal.Kind, signal.OccurredAt);
        await InTransactionAsync(tenantId, async services =>
        {
            await services.GetRequiredService<ISignalWriter>().WriteAsync(signal, Ct);
            await services.GetRequiredService<IMessagePublisher>().PublishAsync(message);
        });
        return message;
    }

    /// <summary>Publishes an already sent message again (a redelivery).</summary>
    public Task RepublishAsync(SignalReceived message) => PublishAsync(message.TenantId, message);

    /// <summary>Publishes <paramref name="message"/> through the outbox, as a handler would (also a redelivery).</summary>
    public Task PublishAsync<TMessage>(Guid tenantId, TMessage message)
        where TMessage : class, IMemorithMessage =>
        InTransactionAsync(tenantId, async services =>
            await services.GetRequiredService<IMessagePublisher>().PublishAsync(message));

    /// <summary>
    /// Runs <paramref name="work"/> in a fresh scope for <paramref name="tenantId"/>, inside a transaction that is
    /// committed afterwards (for direct calls to code that needs one, such as the write cycle).
    /// </summary>
    public async Task<T> InTransactionAsync<T>(Guid tenantId, Func<MemorithDbContext, Task<T>> work)
    {
        await using var scope = PostgresFixture.CreateScope(Services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(Ct);
        var result = await work(db);
        await db.SaveChangesAsync(Ct);
        await transaction.CommitAsync(Ct);
        return result;
    }

    /// <summary>
    /// Runs <paramref name="work"/> in a transaction with the outbox and commits, the way intake does: inside the
    /// execution strategy (the Aspire registration retries), with a fresh scope per attempt.
    /// </summary>
    private async Task InTransactionAsync(Guid tenantId, Func<IServiceProvider, Task> work)
    {
        await using var outer = PostgresFixture.CreateScope(Services, tenantId);
        var strategy = outer.ServiceProvider.GetRequiredService<MemorithDbContext>().Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async ct =>
        {
            await using var scope = PostgresFixture.CreateScope(Services, tenantId);
            await scope.ServiceProvider.GetRequiredService<MemorithDbContext>().Database.BeginTransactionAsync(ct);
            await work(scope.ServiceProvider);
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(ct);
        }, Ct);
    }

    /// <summary>Waits until the Ingestion Worker has processed every one of <paramref name="signals"/>.</summary>
    public async Task WaitProcessedAsync(Guid tenantId, params SignalReceived[] signals)
    {
        var ids = signals.Select(s => s.SignalId).ToList();
        var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
        while (true)
        {
            await using (var scope = PostgresFixture.CreateScope(Services, tenantId))
            {
                var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
                var processed = await db.Signals.CountAsync(s => ids.Contains(s.Id) && s.ProcessedAt != null, Ct);
                if (processed == ids.Count)
                {
                    return;
                }
            }

            if (DateTimeOffset.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting for {ids.Count} signals to be processed.");
            }

            await Task.Delay(100, Ct);
        }
    }

    /// <summary>Runs <paramref name="query"/> in a fresh scope for <paramref name="tenantId"/>.</summary>
    public async Task<T> QueryAsync<T>(Guid tenantId, Func<MemorithDbContext, Task<T>> query)
    {
        await using var scope = PostgresFixture.CreateScope(Services, tenantId);
        return await query(scope.ServiceProvider.GetRequiredService<MemorithDbContext>());
    }
}
