using System.Text.Json;
using Memorith.Core.Catalog;
using Memorith.Infrastructure.Persistence;
using Memorith.IntegrationTests.Persistence;
using Memorith.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Memorith.IntegrationTests.Catalog;

/// <summary>
/// The synthetic travel fixture syncs with the example configuration only (T3c.4): kinds are stored, and each kind is
/// embedded from its own fields.
/// </summary>
public class TravelCatalogSyncTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Samples => Path.Combine(AppContext.BaseDirectory, "samples");

    /// <summary><c>samples/verticals/travel/appsettings.travel.json</c>, flattened into configuration keys.</summary>
    internal static Dictionary<string, string?> TravelSettings() =>
        new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(Samples, "verticals", "travel", "appsettings.travel.json"))
            .Build()
            .AsEnumerable()
            .Where(kv => kv.Value is not null)
            .ToDictionary(kv => kv.Key, kv => kv.Value);

    /// <summary>The fixture's records (<c>samples/catalog/travel/*.json</c>), one JSON object each.</summary>
    internal static string[] TravelRecords() =>
        [.. Directory.GetFiles(Path.Combine(Samples, "catalog", "travel"), "*.json").Order(StringComparer.Ordinal)
            .SelectMany(file => JsonDocument.Parse(File.ReadAllText(file)).RootElement.EnumerateArray().Select(e => e.GetRawText()))];

    [Fact]
    public async Task The_travel_fixture_syncs_with_configuration_only()
    {
        await using var host = await CatalogSyncTestHost.StartAsync(postgres, TravelSettings());
        var tenantId = await host.CreateTenantAsync("travel-sync");
        host.Ai.Generator = new FakeEmbeddingGenerator();
        host.Source.Set(TravelRecords());

        var result = await host.Sync.SyncAsync(tenantId, Ct);

        result.Created.ShouldBe(40);
        result.Failed.ShouldBe(0);
        result.Embedded.ShouldBe(40);

        await using var scope = PostgresFixture.CreateScope(host.Services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        var products = await db.Products.AsNoTracking().ToListAsync(Ct);
        products.Count(p => p.Kind == "destination").ShouldBe(10);
        products.Count(p => p.Kind == "hotel").ShouldBe(30);

        // Each kind's embedding text comes from its own Catalog:Kinds fields.
        var text = scope.ServiceProvider.GetRequiredService<ProductEmbeddingText>();
        var embeddings = await db.ProductEmbeddings.AsNoTracking().ToDictionaryAsync(e => e.ProductId, Ct);
        var bali = products.Single(p => p.Sku == "dst-bali");
        var hotel = products.Single(p => p.Sku == "htl-bali-family");
        text.Build(bali).ShouldStartWith("Bali\ncategories: Beach\ncontinent: Asia\ncountry: Indonesia\nactivities: surfing");
        text.Build(hotel).ShouldStartWith("Lotus Lagoon Family Resort\npopularOptions: family villa, connecting rooms\ndescription: Garden villas");
        embeddings[bali.Id].TextHash.ShouldBe(ProductEmbeddingText.Hash(text.Build(bali)));
        embeddings[hotel.Id].TextHash.ShouldBe(ProductEmbeddingText.Hash(text.Build(hotel)));

        // A second run changes nothing.
        (await host.Sync.SyncAsync(tenantId, Ct)).Unchanged.ShouldBe(40);
    }
}
