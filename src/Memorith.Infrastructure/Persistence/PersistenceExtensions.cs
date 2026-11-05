using Memorith.Core.Access;
using Memorith.Core.Intake;
using Memorith.Core.Signals;
using Memorith.Core.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Memorith.Infrastructure.Persistence;

public static class PersistenceExtensions
{
    /// <summary>
    /// Registers <see cref="MemorithDbContext"/>, the scoped <see cref="ITenantContext"/> and the
    /// persistence services, reading the connection string <c>ConnectionStrings:{connectionStringName}</c>
    /// (provided by the Aspire AppHost). Adds the Aspire health check, tracing, metrics and retries.
    /// </summary>
    public static TBuilder AddMemorithPersistence<TBuilder>(this TBuilder builder, string connectionStringName = "memorith")
        where TBuilder : IHostApplicationBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionStringName);

        builder.Services.AddMemorithPersistence(sp =>
            sp.GetRequiredService<IConfiguration>().GetConnectionString(connectionStringName)
            ?? throw new InvalidOperationException(
                $"Connection string '{connectionStringName}' is missing. Run through the AppHost or set ConnectionStrings__{connectionStringName}."));
        builder.EnrichNpgsqlDbContext<MemorithDbContext>();
        return builder;
    }

    /// <summary>Registers persistence with an explicit connection string (tests, tools).</summary>
    public static IServiceCollection AddMemorithPersistence(this IServiceCollection services, string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        return services.AddMemorithPersistence(_ => connectionString);
    }

    private static IServiceCollection AddMemorithPersistence(this IServiceCollection services, Func<IServiceProvider, string> connectionString)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddScoped<TenantContext>();
        services.TryAddScoped<ITenantContext>(sp => sp.GetRequiredService<TenantContext>());

        // Not pooled: the tenant query filter reads the scoped ITenantContext captured by the context.
        services.AddDbContext<MemorithDbContext>((sp, options) =>
            ConfigureDbContext(options, connectionString(sp)));

        services.TryAddScoped<ISignalWriter, SignalWriter>();
        services.TryAddScoped<IGuestResolver, GuestResolver>();
        services.TryAddScoped<IGuestFinder, GuestFinder>();
        services.TryAddScoped<IApiClientStore, ApiClientStore>();
        return services;
    }

    internal static void ConfigureDbContext(DbContextOptionsBuilder options, string connectionString) =>
        options
            .UseNpgsql(connectionString, npgsql =>
            {
                npgsql.UseVector();
                npgsql.MigrationsHistoryTable("__ef_migrations_history");
            })
            .UseSnakeCaseNamingConvention();
}
