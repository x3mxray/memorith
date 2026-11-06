using Microsoft.Extensions.Caching.StackExchangeRedis;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Memorith.IntegrationTests.Caching;

/// <summary>
/// The shared contract against the optional Valkey L2. RedisCache has no clock hook, so time is real;
/// the contract keeps every wait around a second.
/// </summary>
[Collection(SerialCollection.Name)]
public class ValkeyDistributedCacheTests(ValkeyFixture valkey) : DistributedCacheContractTests
{
    protected override DateTimeOffset Now => DateTimeOffset.UtcNow;

    protected override Task<ServiceProvider> CreateServicesAsync() =>
        Task.FromResult(CacheTestHost.Build(CacheTestHost.ValkeySettings(valkey.ConnectionString)));

    protected override Task AdvanceAsync(TimeSpan by) => Task.Delay(by, Ct);

    [Fact]
    public void The_redis_implementation_is_registered()
    {
        Cache.ShouldBeAssignableTo<RedisCache>();
    }
}
