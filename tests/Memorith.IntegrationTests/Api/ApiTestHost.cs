using System.Net.Http.Json;
using Memorith.Api.Events;
using Memorith.Core.Access;
using Memorith.Core.Ai;
using Memorith.Core.Tenancy;
using Memorith.Infrastructure.Messaging;
using Memorith.Infrastructure.Persistence;
using Memorith.IntegrationTests.Caching;
using Memorith.IntegrationTests.Persistence;
using Memorith.TestKit;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Memorith.IntegrationTests.Api;

/// <summary>
/// Memorith.Api hosted in-process on a fresh migrated database (the real Program, so authentication,
/// rate limiting, the Aspire retrying execution strategy and the publish-only outbox are all the production ones).
/// The only replaced service is <see cref="IAiRoleResolver"/>: models are the TestKit fakes, so no test calls a real LLM.
/// </summary>
public sealed class ApiTestHost : WebApplicationFactory<EventsTelemetry>
{
    private readonly Dictionary<string, string?> _settings;

    private ApiTestHost(string connectionString, IDictionary<string, string?>? settings)
    {
        ConnectionString = connectionString;
        _settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:memorith"] = connectionString,
            ["Cache:L2"] = "postgres",
            ["Messaging:Transport"] = "postgres",
            ["Messaging:Partitions"] = "4",
        };
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
        {
            _settings[key] = value;
        }
    }

    public string ConnectionString { get; }

    /// <summary>The fake model resolver the API uses (deterministic embeddings).</summary>
    public FakeAiRoleResolver Ai { get; } = new();

    public static async Task<ApiTestHost> StartAsync(PostgresFixture postgres, IDictionary<string, string?>? settings = null) =>
        Start(await CacheTestHost.CreateMigratedDatabaseAsync(postgres), settings);

    /// <summary>Starts the API on an existing, migrated database (shared with a Workers-like host, as in production).</summary>
    public static ApiTestHost Start(string connectionString, IDictionary<string, string?>? settings = null)
    {
        var host = new ApiTestHost(connectionString, settings);
        _ = host.Server; // start now, so Wolverine's schema exists before the first test request
        return host;
    }

    /// <summary>Creates a tenant and an API client for it; returns the tenant id and the plain key.</summary>
    public async Task<(Guid TenantId, string Key)> CreateTenantWithKeyAsync(string name, params string[] scopes)
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant(Guid.CreateVersion7(), name, now);
        var key = await AddKeyAsync(tenant, scopes, now);
        return (tenant.Id, key);
    }

    public async Task<string> AddKeyAsync(Tenant tenant, string[] scopes, DateTimeOffset now, bool revoked = false)
    {
        await using var scope = PostgresFixture.CreateScope(Services, tenant.Id);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        if (!await db.Tenants.AnyAsync(t => t.Id == tenant.Id, TestContext.Current.CancellationToken))
        {
            db.Tenants.Add(tenant);
        }

        var key = ApiKeys.Generate();
        var client = new ApiClient(Guid.CreateVersion7(), tenant.Id, "test-client", ApiKeys.Hash(key), ApiKeys.DisplayPrefix(key), scopes, now);
        if (revoked)
        {
            client.Revoke(now);
        }

        db.ApiClients.Add(client);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return key;
    }

    public HttpClient ClientWithKey(string? key)
    {
        var client = CreateClient();
        if (key is not null)
        {
            client.DefaultRequestHeaders.Add("X-Api-Key", key);
        }

        return client;
    }

    public static Task<HttpResponseMessage> PostEventsAsync(HttpClient client, object body) =>
        client.PostAsJsonAsync("/v1/events", body, TestContext.Current.CancellationToken);

    /// <summary>Counts Wolverine envelopes (outbox or partition queues) whose body mentions <paramref name="id"/>.</summary>
    public async Task<long> CountEnvelopesMentioningAsync(Guid id)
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
                $"SELECT count(*) FROM {MessagingOptions.Schema}.\"{table}\" WHERE position(convert_to(@id, 'UTF8') in body) > 0", connection);
            count.Parameters.AddWithValue("id", id.ToString());
            total += (long)(await count.ExecuteScalarAsync(ct))!;
        }

        return total;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.UseEnvironment("Testing");
        builder.ConfigureTestServices(services => services.AddSingleton<IAiRoleResolver>(Ai));
        foreach (var (key, value) in _settings)
        {
            builder.UseSetting(key, value);
        }
    }
}
