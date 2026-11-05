using System.Text.Json;
using Memorith.Core.Catalog;
using Memorith.Core.Guests;
using Memorith.Core.Signals;
using Memorith.Core.Tenancy;
using Memorith.Infrastructure.Persistence;
using Memorith.Infrastructure.RecommendationData;
using Memorith.IntegrationTests.Caching;
using Memorith.IntegrationTests.Persistence;
using Memorith.TestKit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Memorith.IntegrationTests.RecommendationData;

/// <summary>
/// A host with persistence (Aspire's retrying execution strategy, as the CLI would see without the Workers'
/// override) and the recommendation-data jobs, on a fixed clock so reruns are comparable.
/// </summary>
internal sealed class RecoDataTestHost : IAsyncDisposable
{
    /// <summary>The fixed "now" of every run (whole seconds, so Postgres stores it exactly).</summary>
    public static readonly DateTimeOffset Now = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);

    private readonly IHost _host;

    private RecoDataTestHost(IHost host, string connectionString)
    {
        _host = host;
        ConnectionString = connectionString;
    }

    public string ConnectionString { get; }

    public IServiceProvider Services => _host.Services;

    public RecommendationDataJobs Jobs => Services.GetRequiredService<RecommendationDataJobs>();

    public static async Task<RecoDataTestHost> StartAsync(PostgresFixture postgres, IDictionary<string, string?>? settings = null)
    {
        var connectionString = await CacheTestHost.CreateMigratedDatabaseAsync(postgres);
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            DisableDefaults = true,
            ApplicationName = typeof(RecoDataTestHost).Assembly.GetName().Name,
        });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:memorith"] = connectionString,
            ["Recommendation:Jobs:CoPurchase:Lookback"] = "180.00:00:00",
            ["Recommendation:Jobs:CoPurchase:MinSupport"] = "2",
            ["Recommendation:Jobs:CoPurchase:MaxBasketSize"] = "3",
            ["Recommendation:Jobs:Popular:Lookback"] = "30.00:00:00",
            ["Recommendation:Jobs:Popular:HalfLife"] = "7.00:00:00",
        });
        if (settings is not null)
        {
            builder.Configuration.AddInMemoryCollection(settings);
        }

        builder.Services.AddLogging();
        builder.AddMemorithPersistence();
        builder.Services.AddSingleton<TimeProvider>(new FakeClock(Now));
        builder.Services.AddMemorithRecommendationData(builder.Configuration, scheduled: false);

        var host = builder.Build();
        await host.StartAsync(TestContext.Current.CancellationToken);
        return new RecoDataTestHost(host, connectionString);
    }

    public async Task<Guid> CreateTenantAsync(string name)
    {
        var tenant = new Tenant(Guid.CreateVersion7(), name, Now);
        await using var scope = PostgresFixture.CreateScope(Services, tenant.Id);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return tenant.Id;
    }

    public async Task<Guid> CreateGuestAsync(Guid tenantId, bool synthetic = false)
    {
        var guest = new Guest(Guid.CreateVersion7(), tenantId, Now, synthetic);
        await using var scope = PostgresFixture.CreateScope(Services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        db.Guests.Add(guest);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return guest.Id;
    }

    /// <summary>Adds a catalog product. <paramref name="removed"/> marks it removed by a full sync (inactive).</summary>
    public async Task AddProductAsync(Guid tenantId, string sku, string[] categories, bool? isActive = true, bool removed = false)
    {
        var data = new ProductData { Sku = sku, Name = sku, Categories = categories, IsActive = isActive, ContentHash = sku };
        var product = new Product(Guid.CreateVersion7(), tenantId, "json", data, Now);
        if (removed)
        {
            product.MarkRemoved(Now);
        }

        await using var scope = PostgresFixture.CreateScope(Services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        db.Products.Add(product);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>Stores an ORDER signal whose <c>data.items</c> lists <paramref name="skus"/>.</summary>
    public Task OrderAsync(Guid tenantId, Guid guestId, TimeSpan age, params string[] skus) =>
        SignalAsync(tenantId, guestId, SignalKind.Order, age, new { data = new { orderId = Guid.NewGuid().ToString(), items = skus.Select(s => new { productId = s, quantity = 1 }) } });

    /// <summary>Stores a single-product signal (<c>data.productId</c>), e.g. a VIEW or an ADD.</summary>
    public Task ProductSignalAsync(Guid tenantId, Guid guestId, SignalKind kind, TimeSpan age, string sku) =>
        SignalAsync(tenantId, guestId, kind, age, new { data = new { productId = sku } });

    public async Task SignalAsync(Guid tenantId, Guid guestId, SignalKind kind, TimeSpan age, object payload)
    {
        var signal = new Signal(
            Guid.CreateVersion7(), tenantId, guestId, kind, Guid.NewGuid().ToString("N"), "api",
            JsonSerializer.Serialize(payload), Now - age, Now - age);
        await using var scope = PostgresFixture.CreateScope(Services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        db.Signals.Add(signal);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync(CancellationToken.None);
        _host.Dispose();
    }
}
