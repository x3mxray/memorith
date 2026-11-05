using Memorith.Infrastructure.Caching;
using Memorith.Infrastructure.Persistence;
using Memorith.IntegrationTests.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Memorith.IntegrationTests.Caching;

internal static class CacheTestHost
{
    /// <summary>Creates a fresh database with all migrations applied and returns its connection string.</summary>
    public static async Task<string> CreateMigratedDatabaseAsync(PostgresFixture postgres)
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        await using var services = PostgresFixture.BuildServices(connectionString);
        await MemorithDatabaseMigrator.MigrateAsync(services, TestContext.Current.CancellationToken);
        return connectionString;
    }

    /// <summary>Builds a provider with <see cref="CachingExtensions.AddMemorithCaching(IServiceCollection, IConfiguration)"/>.</summary>
    public static ServiceProvider Build(IDictionary<string, string?> settings, TimeProvider? clock = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConfiguration>(configuration);
        if (clock is not null)
        {
            services.AddSingleton(clock);
        }

        return services
            .AddMemorithCaching(configuration)
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    }

    public static Dictionary<string, string?> PostgresSettings(string connectionString) => new()
    {
        ["ConnectionStrings:memorith"] = connectionString,
        ["Cache:L2"] = "postgres",
        ["Cache:Postgres:CleanupEnabled"] = "false",
    };

    public static Dictionary<string, string?> ValkeySettings(string connectionString) => new()
    {
        ["ConnectionStrings:valkey"] = connectionString,
        ["Cache:L2"] = "valkey",
    };

    /// <summary>A key that no other test uses, in the tenant-scoped format.</summary>
    public static string UniqueKey(string name) => CacheKeys.ForTenant(Guid.NewGuid(), "test", name);
}
