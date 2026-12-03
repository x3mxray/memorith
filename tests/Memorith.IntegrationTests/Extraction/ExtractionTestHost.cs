using System.Text.Json;
using System.Text.Json.Nodes;
using Memorith.Core.Ai;
using Memorith.Core.Guests;
using Memorith.Core.Ingestion;
using Memorith.Core.Memory;
using Memorith.Core.Messages;
using Memorith.Core.Signals;
using Memorith.Core.Tenancy;
using Memorith.Infrastructure.Extraction;
using Memorith.Infrastructure.Ingestion;
using Memorith.Infrastructure.Memory;
using Memorith.Infrastructure.Messaging;
using Memorith.Infrastructure.Persistence;
using Memorith.IntegrationTests.Caching;
using Memorith.IntegrationTests.Ingestion;
using Memorith.IntegrationTests.Persistence;
using Memorith.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Wolverine;

namespace Memorith.IntegrationTests.Extraction;

/// <summary>Stand-in for the consumers of <see cref="MemoryChanged"/> (Recommendation Builder, CDP sync).</summary>
public static class ExtractionProbeHandler
{
    public static void Handle(MemoryChanged message, IngestionProbe probe) => probe.Record(message);

    public static void Handle(SessionStarted message, IngestionProbe probe) => probe.Record(message);
}

/// <summary>
/// A Workers-like host for the Extraction role: persistence as in Memorith.Workers (no EF retrying strategy),
/// messaging as a processor, the Extraction role with the TestKit AI fakes (no real model is ever called), the
/// fact expiry job (not scheduled) and a probe for <see cref="MemoryChanged"/>. Ingestion is off unless asked for.
/// </summary>
internal sealed class ExtractionTestHost : IAsyncDisposable
{
    private ExtractionTestHost(IHost host, IngestionProbe probe, FakeAiRoleResolver ai, string connectionString)
    {
        Host = host;
        Probe = probe;
        Ai = ai;
        ConnectionString = connectionString;
    }

    public IHost Host { get; }

    public IngestionProbe Probe { get; }

    public FakeAiRoleResolver Ai { get; }

    public FakeChatClient Extraction => Ai.Chat(AiRole.Extraction);

    public FakeChatClient Consolidation => Ai.Chat(AiRole.Consolidation);

    public string ConnectionString { get; }

    public IServiceProvider Services => Host.Services;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<ExtractionTestHost> StartAsync(PostgresFixture postgres, IDictionary<string, string?>? settings = null)
    {
        var connectionString = await CacheTestHost.CreateMigratedDatabaseAsync(postgres);
        var probe = new IngestionProbe();
        var ai = new FakeAiRoleResolver();
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            DisableDefaults = true,
            ApplicationName = typeof(ExtractionTestHost).Assembly.GetName().Name,
        });

        var configuration = new Dictionary<string, string?>
        {
            ["ConnectionStrings:memorith"] = connectionString,
            ["Messaging:Transport"] = "postgres",
            ["Messaging:Partitions"] = "4",
            ["Memory:Expiry:Enabled"] = "false",
            ["Ingestion:Enabled"] = "false",
            ["Ingestion:SessionInactivityGap"] = "01:00:00",
            ["Ingestion:Batch:MaxAge"] = "01:00:00",
            ["Ingestion:Batch:TimerInterval"] = "00:00:00.200",
            ["Extraction:BudgetRetryDelay"] = "00:00:01",
        };
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
        {
            configuration[key] = value;
        }

        builder.Configuration.AddInMemoryCollection(configuration);
        builder.Services.AddLogging();
        builder.Services.AddSingleton(probe);

        // Registered before the role, so AddMemorithAi's TryAdd keeps the fake.
        builder.Services.AddSingleton<IAiRoleResolver>(ai);

        builder.AddMemorithPersistence(retryOnFailure: false);
        builder.AddMemorithIngestion();
        builder.AddMemorithExtraction();
        builder.AddMemorithFactExpiry();
        builder.AddMemorithMessaging(MessagingRole.Processor, opts =>
        {
            opts.ApplicationAssembly = typeof(ExtractionTestHost).Assembly;
            opts.Discovery.DisableConventionalDiscovery();
            opts.Discovery.IncludeType(typeof(ExtractionProbeHandler));
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Durability.FirstHealthCheckExecution = TimeSpan.FromMilliseconds(100);
            opts.Durability.HealthCheckPollingTime = TimeSpan.FromSeconds(1);
            opts.Durability.CheckAssignmentPeriod = TimeSpan.FromSeconds(1);
            opts.Durability.ScheduledJobFirstExecution = TimeSpan.FromMilliseconds(100);
            opts.Durability.ScheduledJobPollingTime = TimeSpan.FromMilliseconds(250);
        });

        var host = builder.Build();
        await host.StartAsync(Ct);
        return new ExtractionTestHost(host, probe, ai, connectionString);
    }

    public async ValueTask DisposeAsync()
    {
        await Host.StopAsync(CancellationToken.None);
        Host.Dispose();
    }

    public async Task<(Guid TenantId, Guid GuestId)> SeedGuestAsync(string tenantName)
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant(Guid.CreateVersion7(), tenantName, now);
        var guest = new Guest(Guid.CreateVersion7(), tenant.Id, now);
        await using var scope = PostgresFixture.CreateScope(Services, tenant.Id);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        db.Tenants.Add(tenant);
        db.Guests.Add(guest);
        db.IdentityLinks.Add(new IdentityLink(Guid.CreateVersion7(), tenant.Id, guest.Id, IdentityKind.BrowserId, "browser-" + guest.Id.ToString("N"), now));
        await db.SaveChangesAsync(Ct);
        return (tenant.Id, guest.Id);
    }

    /// <summary>An active fact as an earlier write cycle would have left it, embedded with the fake generator.</summary>
    public async Task<MemoryFact> SeedFactAsync(
        Guid tenantId, Guid guestId, FactType type, string subject, string predicate, string value, string text, double confidence = 0.8)
    {
        var at = DateTimeOffset.UtcNow.AddDays(-1);
        var fact = MemoryFact.CreateCandidate(
            Guid.CreateVersion7(at), tenantId, guestId, type, subject, predicate, JsonSerializer.Serialize(value), text, confidence, FactSource.Extraction, at);
        fact.SetEmbedding(FakeEmbeddingGenerator.Vector(text, MemoryFact.EmbeddingDimensions), at);
        fact.Validate(at);
        fact.Activate(at);
        await using var scope = PostgresFixture.CreateScope(Services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        db.MemoryFacts.Add(fact);
        db.FactAudits.Add(FactAudit.For(fact, FactAuditAction.Add, null, FactActors.Model("seed", "extraction.v1"), [], at));
        await db.SaveChangesAsync(Ct);
        return fact;
    }

    /// <summary>
    /// Stores text signals and a closed (ready) batch holding them, and publishes <see cref="ExtractionBatchReady"/>
    /// through the outbox, as the Ingestion Worker does when a batch closes.
    /// </summary>
    public async Task<ExtractionBatchReady> SendBatchAsync(Guid tenantId, Guid guestId, params string[] texts)
    {
        var now = DateTimeOffset.UtcNow;
        var signals = texts.Select((text, i) => new Signal(
            Guid.CreateVersion7(now.AddMilliseconds(i)), tenantId, guestId, SignalKind.Chat, "evt-" + Guid.NewGuid().ToString("N"), "api",
            new JsonObject { ["text"] = text }.ToJsonString(), now.AddMilliseconds(i), now)).ToList();
        var batch = new ExtractionBatch(Guid.CreateVersion7(now), tenantId, guestId, now);
        var window = new BatchWindow(100, TimeSpan.FromHours(1), TimeSpan.FromHours(1));
        foreach (var signal in signals)
        {
            batch.Add(signal.Id, signal.OccurredAt, window);
        }

        batch.Close(BatchCloseReason.MaxSignals, now, park: false);
        var message = new ExtractionBatchReady(tenantId, guestId, batch.Id, [.. batch.SignalIds], now);

        await using var scope = PostgresFixture.CreateScope(Services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        await db.Database.BeginTransactionAsync(Ct);
        foreach (var signal in signals)
        {
            await scope.ServiceProvider.GetRequiredService<ISignalWriter>().WriteAsync(signal, Ct);
        }

        db.ExtractionBatches.Add(batch);
        await scope.ServiceProvider.GetRequiredService<IMessagePublisher>().PublishAsync(message);
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(Ct);
        return message;
    }

    /// <summary>Waits until none of the batch's signals is pending any more (the batch was handled and committed).</summary>
    public async Task WaitHandledAsync(ExtractionBatchReady batch)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
        while (true)
        {
            var pending = await QueryAsync(batch.TenantId, db =>
                db.Signals.CountAsync(s => batch.SignalIds.Contains(s.Id) && s.ExtractionState == ExtractionState.Pending, Ct));
            if (pending == 0)
            {
                return;
            }

            if (DateTimeOffset.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting for batch {batch.BatchId} to be handled.");
            }

            await Task.Delay(100, Ct);
        }
    }

    public async Task<T> QueryAsync<T>(Guid tenantId, Func<MemorithDbContext, Task<T>> query)
    {
        await using var scope = PostgresFixture.CreateScope(Services, tenantId);
        return await query(scope.ServiceProvider.GetRequiredService<MemorithDbContext>());
    }

    public Task<List<MemoryFact>> FactsAsync(Guid tenantId, Guid guestId) =>
        QueryAsync(tenantId, db => db.MemoryFacts.Where(f => f.GuestId == guestId).OrderBy(f => f.CreatedAt).ToListAsync(Ct));

    public Task<List<FactAudit>> AuditsAsync(Guid tenantId, Guid guestId) =>
        QueryAsync(tenantId, db => db.FactAudits.Where(a => a.GuestId == guestId).OrderBy(a => a.At).ThenBy(a => a.Id).ToListAsync(Ct));

    public Task<List<ExtractionState>> SignalStatesAsync(ExtractionBatchReady batch) =>
        QueryAsync(batch.TenantId, db => db.Signals.Where(s => batch.SignalIds.Contains(s.Id)).Select(s => s.ExtractionState).ToListAsync(Ct));

    /// <summary>Runs raw SQL against the host's database (fault injection).</summary>
    public async Task ExecuteSqlAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    /// <summary>Counts the rows of a SQL query (e.g. Wolverine's dead letters).</summary>
    public async Task<long> CountAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync(Ct), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>The JSON the Extraction model returns for <paramref name="facts"/> (structured output shape).</summary>
    public static string ExtractionJson(params object[] facts) => JsonSerializer.Serialize(new { facts });

    /// <summary>One fact in the Extraction model's output.</summary>
    public static object Fact(
        string type,
        string subject,
        string predicate,
        string value,
        string text,
        double confidence = 0.9,
        int source = 1,
        string sensitiveCategory = "none",
        string? expiresAt = null,
        bool retracts = false,
        string about = "self",
        string? aboutRelation = null) => new Dictionary<string, object?>
        {
            ["source"] = source,
            ["type"] = type,
            ["subject"] = subject,
            ["predicate"] = predicate,
            ["value"] = value,
            ["text"] = text,
            ["confidence"] = confidence,
            ["sensitive_category"] = sensitiveCategory,
            ["expires_at"] = expiresAt,
            ["retracts"] = retracts,
            ["about"] = about,
            ["about_relation"] = aboutRelation,
        };
}
