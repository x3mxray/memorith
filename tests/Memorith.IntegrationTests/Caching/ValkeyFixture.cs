using Testcontainers.Redis;

[assembly: AssemblyFixture(typeof(Memorith.IntegrationTests.Caching.ValkeyFixture))]

namespace Memorith.IntegrationTests.Caching;

/// <summary>
/// One <c>valkey/valkey:8</c> container (BSD-3-Clause) for the whole test assembly, for the optional
/// Valkey L2. Tests isolate themselves with unique keys.
/// </summary>
public sealed class ValkeyFixture : IAsyncLifetime
{
    public const string Image = "valkey/valkey:8";

    private readonly RedisContainer _container = new RedisBuilder(Image).Build();

    /// <summary>StackExchange.Redis configuration string (<c>host:port</c>).</summary>
    public string ConnectionString => _container.GetConnectionString();

    public async ValueTask InitializeAsync() => await _container.StartAsync();

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();
}
