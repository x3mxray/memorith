using Memorith.Core.Access;
using Memorith.Core.Intake;
using Memorith.Core.RecommendationData;
using Memorith.Core.Signals;
using Memorith.Core.Tenancy;
using Memorith.Infrastructure.RecommendationData;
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
    /// (provided by the Aspire AppHost). Adds the Aspire health check, tracing, metrics and (unless
    /// <paramref name="retryOnFailure"/> is false) EF Core's retrying execution strategy.
    /// </summary>
    /// <param name="builder">The host builder.</param>
    /// <param name="connectionStringName">Name of the Memorith database connection string.</param>
    /// <param name="retryOnFailure">
    /// False for processes that handle messages (<c>Memorith.Workers</c>): Wolverine's transactional handlers open
    /// an explicit transaction, which the retrying strategy forbids, so Wolverine refuses to start. Transient
    /// failures there are retried by Wolverine's error policy instead (<c>AddMemorithMessaging</c>).
    /// </param>
    public static TBuilder AddMemorithPersistence<TBuilder>(this TBuilder builder, string connectionStringName = "memorith", bool retryOnFailure = true)
        where TBuilder : IHostApplicationBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionStringName);

        builder.Services.AddMemorithPersistence(sp =>
            sp.GetRequiredService<IConfiguration>().GetConnectionString(connectionStringName)
            ?? throw new InvalidOperationException(
                $"Connection string '{connectionStringName}' is missing. Run through the AppHost or set ConnectionStrings__{connectionStringName}."));
        builder.EnrichNpgsqlDbContext<MemorithDbContext>(settings =>
        {
            if (!retryOnFailure)
            {
                settings.DisableRetry = true;
            }
        });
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
        // Read side of the recommendation-data jobs (T3.3), for the engine's providers and the endpoint fallback.
        services.TryAddScoped<ICoPurchaseStore, CoPurchaseStore>();
        services.TryAddScoped<IPopularItemsStore, PopularItemsStore>();
        // Read side of the profile builder (T3.1), for warm-up, the endpoint and the playground.
        services.TryAddScoped<Memorith.Core.Recommendations.IGuestProfileStore, Profiles.GuestProfileStore>();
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
