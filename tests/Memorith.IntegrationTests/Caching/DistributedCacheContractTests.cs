using System.Text;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Memorith.IntegrationTests.Caching;

/// <summary>
/// The <see cref="IDistributedCache"/> behaviour every L2 must have (ADR-0006). Runs against the Postgres
/// L2 with a fake clock and against Valkey in real time, so durations are kept to about a second.
/// Timelines are in units of <see cref="Unit"/>: entries with a sliding window of one unit must survive a
/// gap of 0.6 units and be gone after 1.5 units without access.
/// </summary>
public abstract class DistributedCacheContractTests : IAsyncLifetime
{
    /// <summary>Sliding window and absolute lifetime used by the expiry tests.</summary>
    protected static readonly TimeSpan Unit = TimeSpan.FromSeconds(1);

    private ServiceProvider? _services;

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected IDistributedCache Cache => _services!.GetRequiredService<IDistributedCache>();

    protected IServiceProvider Services => _services!;

    /// <summary>The cache's notion of now (fake clock or wall clock).</summary>
    protected abstract DateTimeOffset Now { get; }

    public async ValueTask InitializeAsync() => _services = await CreateServicesAsync();

    public async ValueTask DisposeAsync()
    {
        if (_services is not null)
        {
            await _services.DisposeAsync();
        }

        GC.SuppressFinalize(this);
    }

    /// <summary>Builds the provider whose <see cref="IDistributedCache"/> is under test.</summary>
    protected abstract Task<ServiceProvider> CreateServicesAsync();

    /// <summary>Moves the cache's time forward (advances the fake clock, or waits).</summary>
    protected abstract Task AdvanceAsync(TimeSpan by);

    private static TimeSpan Units(double count) => Unit * count;

    private static byte[] Bytes(string value) => Encoding.UTF8.GetBytes(value);

    private static DistributedCacheEntryOptions Absolute(TimeSpan relative) =>
        new() { AbsoluteExpirationRelativeToNow = relative };

    [Fact]
    public async Task Get_of_a_missing_key_returns_null()
    {
        (await Cache.GetAsync(CacheTestHost.UniqueKey("missing"), Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task Set_then_get_returns_the_value_and_set_again_overwrites_it()
    {
        var key = CacheTestHost.UniqueKey("set");

        await Cache.SetAsync(key, Bytes("one"), Absolute(TimeSpan.FromMinutes(5)), Ct);
        (await Cache.GetAsync(key, Ct)).ShouldBe(Bytes("one"));

        await Cache.SetAsync(key, Bytes("two"), Absolute(TimeSpan.FromMinutes(5)), Ct);
        (await Cache.GetAsync(key, Ct)).ShouldBe(Bytes("two"));
    }

    [Fact]
    public async Task Remove_deletes_the_entry()
    {
        var key = CacheTestHost.UniqueKey("remove");
        await Cache.SetAsync(key, Bytes("value"), Absolute(TimeSpan.FromMinutes(5)), Ct);

        await Cache.RemoveAsync(key, Ct);

        (await Cache.GetAsync(key, Ct)).ShouldBeNull();
        await Cache.RemoveAsync(key, Ct); // removing a missing key is a no-op
    }

    [Fact]
    public void Synchronous_api_sets_gets_refreshes_and_removes()
    {
        var key = CacheTestHost.UniqueKey("sync");

        Cache.Set(key, Bytes("value"), new DistributedCacheEntryOptions { SlidingExpiration = TimeSpan.FromMinutes(5) });
        Cache.Get(key).ShouldBe(Bytes("value"));
        Cache.Refresh(key);
        Cache.Remove(key);

        Cache.Get(key).ShouldBeNull();
    }

    [Fact]
    public async Task Entry_with_relative_absolute_expiry_disappears_after_it()
    {
        var key = CacheTestHost.UniqueKey("absolute-relative");
        await Cache.SetAsync(key, Bytes("value"), Absolute(Unit), Ct);

        await AdvanceAsync(Units(0.6));
        (await Cache.GetAsync(key, Ct)).ShouldNotBeNull();

        await AdvanceAsync(Units(0.9));
        (await Cache.GetAsync(key, Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task Entry_with_absolute_expiry_date_disappears_after_it_even_when_read()
    {
        // RedisCache truncates the remaining lifetime of an absolute date to whole seconds, so the date is
        // 1.5 units out: Valkey keeps the entry for 1 unit, Postgres for 1.5; both are gone at 2.
        var key = CacheTestHost.UniqueKey("absolute-date");
        await Cache.SetAsync(key, Bytes("value"), new DistributedCacheEntryOptions { AbsoluteExpiration = Now + Units(1.5) }, Ct);

        await AdvanceAsync(Units(0.6));
        (await Cache.GetAsync(key, Ct)).ShouldNotBeNull();
        await Cache.RefreshAsync(key, Ct);

        await AdvanceAsync(Units(1.4));
        (await Cache.GetAsync(key, Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task Absolute_expiry_in_the_past_is_rejected()
    {
        var options = new DistributedCacheEntryOptions { AbsoluteExpiration = Now - TimeSpan.FromMinutes(1) };

        await Should.ThrowAsync<ArgumentOutOfRangeException>(
            () => Cache.SetAsync(CacheTestHost.UniqueKey("past"), Bytes("value"), options, Ct));
    }

    [Fact]
    public async Task Sliding_expiry_is_extended_by_get()
    {
        var key = CacheTestHost.UniqueKey("sliding-get");
        await Cache.SetAsync(key, Bytes("value"), new DistributedCacheEntryOptions { SlidingExpiration = Unit }, Ct);

        await AdvanceAsync(Units(0.6));
        (await Cache.GetAsync(key, Ct)).ShouldNotBeNull();
        await AdvanceAsync(Units(0.6));
        (await Cache.GetAsync(key, Ct)).ShouldNotBeNull(); // 1.2 units after the set: alive only because Get renewed it

        await AdvanceAsync(Units(1.5));
        (await Cache.GetAsync(key, Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task Sliding_expiry_is_extended_by_refresh()
    {
        var key = CacheTestHost.UniqueKey("sliding-refresh");
        await Cache.SetAsync(key, Bytes("value"), new DistributedCacheEntryOptions { SlidingExpiration = Unit }, Ct);

        await AdvanceAsync(Units(0.6));
        await Cache.RefreshAsync(key, Ct);
        await AdvanceAsync(Units(0.6));
        await Cache.RefreshAsync(key, Ct);
        await AdvanceAsync(Units(0.6));
        (await Cache.GetAsync(key, Ct)).ShouldNotBeNull(); // 1.8 units after the set

        await AdvanceAsync(Units(1.5));
        (await Cache.GetAsync(key, Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task Sliding_renewals_never_pass_the_absolute_expiry()
    {
        var key = CacheTestHost.UniqueKey("sliding-capped");
        var options = new DistributedCacheEntryOptions { SlidingExpiration = Unit, AbsoluteExpirationRelativeToNow = Units(1.5) };
        await Cache.SetAsync(key, Bytes("value"), options, Ct);

        await AdvanceAsync(Units(0.6));
        (await Cache.GetAsync(key, Ct)).ShouldNotBeNull();
        await AdvanceAsync(Units(0.6));
        (await Cache.GetAsync(key, Ct)).ShouldNotBeNull();

        // 1.8 units: past the absolute limit, although the last read was only 0.6 units ago.
        await AdvanceAsync(Units(0.6));
        (await Cache.GetAsync(key, Ct)).ShouldBeNull();
    }
}
