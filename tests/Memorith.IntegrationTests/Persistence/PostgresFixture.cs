using Memorith.Core.Tenancy;
using Memorith.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;

[assembly: AssemblyFixture(typeof(Memorith.IntegrationTests.Persistence.PostgresFixture))]

namespace Memorith.IntegrationTests.Persistence;

/// <summary>
/// One <c>pgvector/pgvector:pg17</c> container for the whole test assembly. Each test class gets its own
/// empty database from <see cref="CreateDatabaseAsync"/>, so tests never share rows.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    public const string Image = "pgvector/pgvector:pg17";

    // Test classes run in parallel, each with its own database and (for messaging hosts) several Wolverine
    // connection pools, so the default max_connections of 100 runs out ("53300: too many clients").
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder(Image)
        .WithCommand("-c", "max_connections=500")
        .Build();

    public async ValueTask InitializeAsync() => await _container.StartAsync();

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();

    /// <summary>Creates a new, empty database and returns its connection string.</summary>
    public async Task<string> CreateDatabaseAsync()
    {
        var name = "memorith_" + Guid.NewGuid().ToString("N")[..12];
        await using (var connection = new NpgsqlConnection(_container.GetConnectionString()))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", connection);
            await command.ExecuteNonQueryAsync();
        }

        return new NpgsqlConnectionStringBuilder(_container.GetConnectionString()) { Database = name }.ConnectionString;
    }

    /// <summary>Creates a fresh database, applies all migrations and returns a service provider for it.</summary>
    public async Task<ServiceProvider> CreateMigratedServicesAsync()
    {
        var services = BuildServices(await CreateDatabaseAsync());
        await MemorithDatabaseMigrator.MigrateAsync(services, TestContext.Current.CancellationToken);
        return services;
    }

    public static ServiceProvider BuildServices(string connectionString) =>
        new ServiceCollection()
            .AddLogging()
            .AddMemorithPersistence(connectionString)
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

    /// <summary>A scope whose <see cref="ITenantContext"/> is set to <paramref name="tenantId"/> (or none).</summary>
    public static AsyncServiceScope CreateScope(IServiceProvider services, Guid? tenantId)
    {
        var scope = services.CreateAsyncScope();
        if (tenantId is { } id)
        {
            scope.ServiceProvider.GetRequiredService<TenantContext>().SetTenant(id);
        }

        return scope;
    }
}
