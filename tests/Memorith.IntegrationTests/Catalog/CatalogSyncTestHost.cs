using System.Runtime.CompilerServices;
using System.Text.Json;
using Memorith.Core.Ai;
using Memorith.Core.Catalog;
using Memorith.Core.Tenancy;
using Memorith.Infrastructure.Catalog;
using Memorith.Infrastructure.Messaging;
using Memorith.Infrastructure.Persistence;
using Memorith.IntegrationTests.Caching;
using Memorith.IntegrationTests.Persistence;
using Memorith.TestKit;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Memorith.IntegrationTests.Catalog;

/// <summary>
/// A host with persistence, publish-only messaging (so <c>CatalogChanged</c> envelopes stay in the partition
/// queues where tests can count them), an in-memory catalog source and a switchable fake embedding role.
/// </summary>
internal sealed class CatalogSyncTestHost : IAsyncDisposable
{
    private readonly IHost _host;

    private CatalogSyncTestHost(IHost host, string connectionString)
    {
        _host = host;
        ConnectionString = connectionString;
    }

    public string ConnectionString { get; }

    public IServiceProvider Services => _host.Services;

    public InMemoryCatalogSource Source => Services.GetRequiredService<InMemoryCatalogSource>();

    public SwitchableAiRoleResolver Ai => Services.GetRequiredService<SwitchableAiRoleResolver>();

    public CatalogSync Sync => Services.GetRequiredService<CatalogSync>();

    public static async Task<CatalogSyncTestHost> StartAsync(PostgresFixture postgres, IDictionary<string, string?>? settings = null)
    {
        var connectionString = await CacheTestHost.CreateMigratedDatabaseAsync(postgres);
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            DisableDefaults = true,
            ApplicationName = typeof(CatalogSyncTestHost).Assembly.GetName().Name,
        });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:memorith"] = connectionString,
            ["Messaging:Transport"] = "postgres",
            ["Messaging:Partitions"] = "4",
            ["Catalog:Sync:BatchSize"] = "3",
            ["Catalog:Sync:EmbeddingBatchSize"] = "4",
        });
        if (settings is not null)
        {
            builder.Configuration.AddInMemoryCollection(settings);
        }

        var catalog = new CatalogOptions();
        builder.Configuration.GetSection(CatalogOptions.SectionName).Bind(catalog);
        catalog.Split.Fields.Add("olfactoryFamily");

        builder.Services.AddLogging();
        // The host-builder overload, as in the Workers: it adds Aspire's retrying execution strategy.
        builder.AddMemorithPersistence();
        builder.AddMemorithMessaging(MessagingRole.PublishOnly, opts => opts.Discovery.DisableConventionalDiscovery());
        builder.Services.AddSingleton(catalog);
        builder.Services.AddSingleton<CatalogFieldMapper>();
        builder.Services.AddSingleton<InMemoryCatalogSource>();
        builder.Services.AddSingleton<ICatalogSource>(sp => sp.GetRequiredService<InMemoryCatalogSource>());
        builder.Services.AddSingleton<SwitchableAiRoleResolver>();
        builder.Services.AddSingleton<IAiRoleResolver>(sp => sp.GetRequiredService<SwitchableAiRoleResolver>());
        builder.Services.AddMemorithCatalogSync(builder.Configuration, scheduled: false);

        var host = builder.Build();
        await host.StartAsync(TestContext.Current.CancellationToken);
        return new CatalogSyncTestHost(host, connectionString);
    }

    public async Task<Guid> CreateTenantAsync(string name)
    {
        var tenant = new Tenant(Guid.CreateVersion7(), name, DateTimeOffset.UtcNow);
        await using var scope = PostgresFixture.CreateScope(Services, tenant.Id);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return tenant.Id;
    }

    /// <summary>Counts <c>CatalogChanged</c> envelopes (outbox or partition queues) whose body mentions <paramref name="text"/>.</summary>
    public async Task<long> CountEnvelopesMentioningAsync(string text)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(ct);

        var tables = new List<string>();
        await using (var list = new NpgsqlCommand(
            "SELECT table_name FROM information_schema.columns WHERE table_schema = @schema AND column_name = 'body'", connection))
        {
            list.Parameters.AddWithValue("schema", MessagingOptions.Schema);
            await using var reader = await list.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                tables.Add(reader.GetString(0));
            }
        }

        long total = 0;
        foreach (var table in tables)
        {
            await using var count = new NpgsqlCommand(
                $"SELECT count(*) FROM {MessagingOptions.Schema}.\"{table}\" WHERE position(convert_to(@text, 'UTF8') in body) > 0", connection);
            count.Parameters.AddWithValue("text", text);
            total += (long)(await count.ExecuteScalarAsync(ct))!;
        }

        return total;
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync(CancellationToken.None);
        _host.Dispose();
    }
}

/// <summary>A catalog source whose records tests set directly (JSON objects, or read errors).</summary>
internal sealed class InMemoryCatalogSource : ICatalogSource
{
    public string Name => "json";

    /// <summary>The feed, by position. A value starting with <c>!</c> is a read error with that message.</summary>
    public List<string> Records { get; } = [];

    public void Set(params string[] records)
    {
        Records.Clear();
        Records.AddRange(records);
    }

    public async IAsyncEnumerable<CatalogRecord> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        for (var i = 0; i < Records.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var location = $"memory[{i}]";
            if (Records[i].StartsWith('!'))
            {
                yield return CatalogRecord.Failed(location, Records[i][1..]);
                continue;
            }

            using var document = JsonDocument.Parse(Records[i]);
            yield return CatalogRecord.Read(location, document.RootElement.Clone());
        }
    }
}

/// <summary>An <see cref="IAiRoleResolver"/> whose embedding generator tests can swap (another model, a budget failure).</summary>
internal sealed class SwitchableAiRoleResolver : IAiRoleResolver
{
    private readonly FakeAiRoleResolver _inner = new();

    public IEmbeddingGenerator<string, Embedding<float>> Generator { get; set; } = new FakeEmbeddingGenerator();

    public string Model { get; set; } = "fake-embedding";

    public IChatClient GetChatClient(AiRole role) => _inner.GetChatClient(role);

    public IEmbeddingGenerator<string, Embedding<float>> GetEmbeddingGenerator(AiRole role = AiRole.Embedding) => Generator;

    public AiRoleInfo Describe(AiRole role) => new(role, "fake", Model, 512);
}

/// <summary>Fails every call the way the budget guard does.</summary>
internal sealed class BudgetExhaustedEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    public int CallCount { get; private set; }

    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        CallCount++;
        var tenant = AiCallContext.Current?.TenantId ?? "none";
        throw new BudgetExceededException(tenant, DateOnly.FromDateTime(DateTime.UtcNow), 100, 100);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}
