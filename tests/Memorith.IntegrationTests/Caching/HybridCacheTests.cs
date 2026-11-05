using Memorith.IntegrationTests.Persistence;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Shouldly;

namespace Memorith.IntegrationTests.Caching;

/// <summary>HybridCache as registered by <c>AddMemorithCaching</c>, end to end over each L2.</summary>
public class HybridCacheTests(PostgresFixture postgres, ValkeyFixture valkey)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_new_instance_misses_L1_and_hits_the_postgres_L2()
    {
        var settings = CacheTestHost.PostgresSettings(await CacheTestHost.CreateMigratedDatabaseAsync(postgres));

        await ShouldReadThroughL2Async(settings);
    }

    [Fact]
    public async Task A_new_instance_misses_L1_and_hits_the_valkey_L2()
    {
        await ShouldReadThroughL2Async(CacheTestHost.ValkeySettings(valkey.ConnectionString));
    }

    [Fact]
    public async Task Without_an_L2_a_new_instance_computes_again()
    {
        var settings = new Dictionary<string, string?> { ["Cache:L2"] = "none" };
        var key = CacheTestHost.UniqueKey("l1-only");

        await using (var first = CacheTestHost.Build(settings))
        {
            first.GetService<IDistributedCache>().ShouldBeNull();
            (await GetOrCreateAsync(first, key, "first")).ShouldBe("first");
            (await GetOrCreateAsync(first, key, "unused")).ShouldBe("first"); // L1 hit
        }

        await using var second = CacheTestHost.Build(settings);
        (await GetOrCreateAsync(second, key, "second")).ShouldBe("second");
    }

    [Fact]
    public async Task Default_entry_options_come_from_configuration_and_reach_the_L2_row()
    {
        var connectionString = await CacheTestHost.CreateMigratedDatabaseAsync(postgres);
        var settings = new Dictionary<string, string?>(CacheTestHost.PostgresSettings(connectionString))
        {
            ["Cache:DefaultExpiration"] = "00:07:00",
            ["Cache:LocalExpiration"] = "00:00:30",
        };
        await using var services = CacheTestHost.Build(settings);

        var defaults = services.GetRequiredService<IOptions<HybridCacheOptions>>().Value.DefaultEntryOptions.ShouldNotBeNull();
        defaults.Expiration.ShouldBe(TimeSpan.FromMinutes(7));
        defaults.LocalCacheExpiration.ShouldBe(TimeSpan.FromSeconds(30));

        var key = CacheTestHost.UniqueKey("defaults");
        await GetOrCreateAsync(services, key, "value");
        await WaitForL2WriteAsync(services, key);

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("SELECT extract(epoch FROM expires_at - now())::float8 FROM cache_entry WHERE key = $1", connection);
        command.Parameters.AddWithValue(key);
        var secondsLeft = (double)(await command.ExecuteScalarAsync(Ct))!;
        secondsLeft.ShouldBeInRange(6 * 60, 7 * 60 + 5);
    }

    private static async Task ShouldReadThroughL2Async(Dictionary<string, string?> settings)
    {
        var key = CacheTestHost.UniqueKey("read-through");

        await using (var writer = CacheTestHost.Build(settings))
        {
            (await GetOrCreateAsync(writer, key, "from-first-instance")).ShouldBe("from-first-instance");
            await WaitForL2WriteAsync(writer, key);
        }

        // A new provider has an empty L1, so the value can only come from L2; the factory must not run.
        await using var reader = CacheTestHost.Build(settings);
        var factoryCalls = 0;
        var value = await reader.GetRequiredService<HybridCache>().GetOrCreateAsync(
            key,
            _ =>
            {
                factoryCalls++;
                return ValueTask.FromResult("recomputed");
            },
            cancellationToken: Ct);

        value.ShouldBe("from-first-instance");
        factoryCalls.ShouldBe(0);
    }

    /// <summary>HybridCache returns the factory result before its L2 write completes, so wait for the write.</summary>
    private static async Task WaitForL2WriteAsync(IServiceProvider services, string key)
    {
        var l2 = services.GetRequiredService<IDistributedCache>();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (await l2.GetAsync(key, Ct) is null)
        {
            DateTime.UtcNow.ShouldBeLessThan(deadline, "HybridCache never wrote the entry to L2");
            await Task.Delay(20, Ct);
        }
    }

    private static ValueTask<string> GetOrCreateAsync(IServiceProvider services, string key, string value) =>
        services.GetRequiredService<HybridCache>().GetOrCreateAsync(key, _ => ValueTask.FromResult(value), cancellationToken: Ct);
}
