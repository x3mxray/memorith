using System.Text;
using Memorith.Infrastructure.Caching;
using Memorith.IntegrationTests.Persistence;
using Memorith.TestKit;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;

namespace Memorith.IntegrationTests.Caching;

/// <summary>The shared contract against the Postgres L2, with a fake clock, plus Postgres-only behaviour.</summary>
public class PostgresDistributedCacheTests(PostgresFixture postgres) : DistributedCacheContractTests
{
    private readonly FakeClock _clock = new(new DateTimeOffset(2026, 11, 5, 12, 0, 0, TimeSpan.Zero));
    private string _connectionString = "";

    protected override DateTimeOffset Now => _clock.GetUtcNow();

    protected override async Task<ServiceProvider> CreateServicesAsync()
    {
        _connectionString = await CacheTestHost.CreateMigratedDatabaseAsync(postgres);
        return CacheTestHost.Build(CacheTestHost.PostgresSettings(_connectionString), _clock);
    }

    protected override Task AdvanceAsync(TimeSpan by)
    {
        _clock.Advance(by);
        return Task.CompletedTask;
    }

    [Fact]
    public void The_postgres_implementation_is_registered()
    {
        Cache.ShouldBeOfType<PostgresDistributedCache>();
    }

    [Fact]
    public async Task Cache_entry_is_an_unlogged_table()
    {
        var persistence = await ScalarAsync<string>("SELECT relpersistence::text FROM pg_class WHERE relname = 'cache_entry'");
        persistence.ShouldBe("u");
    }

    [Fact]
    public async Task Stored_row_holds_sliding_seconds_and_the_absolute_limit()
    {
        var key = CacheTestHost.UniqueKey("row");
        var options = new DistributedCacheEntryOptions
        {
            SlidingExpiration = TimeSpan.FromSeconds(90.2),
            AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(1),
        };

        await Cache.SetAsync(key, [1, 2, 3], options, Ct);

        (await ScalarAsync<int>($"SELECT sliding_seconds FROM cache_entry WHERE key = '{key}'")).ShouldBe(91);
        (await ScalarAsync<DateTime>($"SELECT absolute_expires_at FROM cache_entry WHERE key = '{key}'"))
            .ShouldBe((Now + TimeSpan.FromHours(1)).UtcDateTime);
        (await ScalarAsync<DateTime>($"SELECT expires_at FROM cache_entry WHERE key = '{key}'"))
            .ShouldBe((Now + TimeSpan.FromSeconds(91)).UtcDateTime);
    }

    [Fact]
    public async Task Entry_without_any_expiry_gets_the_default_sliding_window()
    {
        var key = CacheTestHost.UniqueKey("default");
        await Cache.SetAsync(key, [1], new DistributedCacheEntryOptions(), Ct);

        (await ScalarAsync<int>($"SELECT sliding_seconds FROM cache_entry WHERE key = '{key}'"))
            .ShouldBe((int)new PostgresCacheOptions().DefaultSlidingExpiration.TotalSeconds);
    }

    [Fact]
    public async Task Entry_is_gone_exactly_at_its_expiry()
    {
        var key = CacheTestHost.UniqueKey("boundary");
        await Cache.SetAsync(key, [1], new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(10) }, Ct);

        _clock.Advance(TimeSpan.FromSeconds(10) - TimeSpan.FromMilliseconds(1));
        (await Cache.GetAsync(key, Ct)).ShouldNotBeNull();
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        (await Cache.GetAsync(key, Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task Cleanup_deletes_expired_rows_in_batches_and_keeps_live_ones()
    {
        var expired = Enumerable.Range(0, 7).Select(i => CacheTestHost.UniqueKey($"expired-{i}")).ToList();
        foreach (var key in expired)
        {
            await Cache.SetAsync(key, Encoding.UTF8.GetBytes(key), new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(1) }, Ct);
        }

        var live = CacheTestHost.UniqueKey("live");
        await Cache.SetAsync(live, [1], new DistributedCacheEntryOptions { SlidingExpiration = TimeSpan.FromMinutes(10) }, Ct);
        _clock.Advance(TimeSpan.FromMinutes(2));

        await using var services = CacheTestHost.Build(
            new Dictionary<string, string?>(CacheTestHost.PostgresSettings(_connectionString)) { ["Cache:Postgres:CleanupBatchSize"] = "3" },
            _clock);
        var cleanup = services.GetRequiredService<PostgresCacheCleanupService>();

        (await cleanup.DeleteExpiredAsync(Ct)).ShouldBe(7);
        (await cleanup.DeleteExpiredAsync(Ct)).ShouldBe(0);
        (await ScalarAsync<long>("SELECT count(*) FROM cache_entry")).ShouldBe(1);
        (await Cache.GetAsync(live, Ct)).ShouldNotBeNull();
    }

    [Fact]
    public async Task Concurrent_cleanups_split_the_work_without_errors()
    {
        for (var i = 0; i < 200; i++)
        {
            await Cache.SetAsync(CacheTestHost.UniqueKey($"bulk-{i}"), [1], new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(1) }, Ct);
        }

        _clock.Advance(TimeSpan.FromMinutes(2));

        var settings = new Dictionary<string, string?>(CacheTestHost.PostgresSettings(_connectionString)) { ["Cache:Postgres:CleanupBatchSize"] = "10" };
        await using var first = CacheTestHost.Build(settings, _clock);
        await using var second = CacheTestHost.Build(settings, _clock);

        var deleted = await Task.WhenAll(
            first.GetRequiredService<PostgresCacheCleanupService>().DeleteExpiredAsync(Ct),
            second.GetRequiredService<PostgresCacheCleanupService>().DeleteExpiredAsync(Ct));

        deleted.Sum().ShouldBe(200);
        (await ScalarAsync<long>("SELECT count(*) FROM cache_entry")).ShouldBe(0);
    }

    [Fact]
    public async Task Cleanup_service_runs_when_the_host_starts()
    {
        var key = CacheTestHost.UniqueKey("hosted");
        await Cache.SetAsync(key, [1], new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(1) }, Ct);
        _clock.Advance(TimeSpan.FromMinutes(2));

        await using var services = CacheTestHost.Build(
            new Dictionary<string, string?>(CacheTestHost.PostgresSettings(_connectionString)) { ["Cache:Postgres:CleanupEnabled"] = "true" },
            _clock);
        var hosted = services.GetServices<IHostedService>().OfType<PostgresCacheCleanupService>().ShouldHaveSingleItem();

        await hosted.StartAsync(Ct);
        try
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (await ScalarAsync<long>("SELECT count(*) FROM cache_entry") > 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(50, Ct);
            }

            (await ScalarAsync<long>("SELECT count(*) FROM cache_entry")).ShouldBe(0);
        }
        finally
        {
            await hosted.StopAsync(Ct);
        }
    }

    private async Task<T> ScalarAsync<T>(string sql)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync(Ct))!;
    }
}
