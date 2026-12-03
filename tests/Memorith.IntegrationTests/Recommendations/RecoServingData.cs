using System.Text.Json;
using Memorith.Core.Catalog;
using Memorith.Core.Guests;
using Memorith.Core.RecommendationData;
using Memorith.Core.Recommendations;
using Memorith.Core.Tenancy;
using Memorith.Infrastructure.Persistence;
using Memorith.Infrastructure.Profiles;
using Memorith.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Memorith.IntegrationTests.Recommendations;

/// <summary>Seeds what the read path and the warm-up read: products with embeddings, profiles, co-purchase and popular rows.</summary>
internal sealed class RecoServingData(IServiceProvider services, string connectionString)
{
    public const int Dims = ProductEmbedding.EmbeddingDimensions;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A unit vector mixing the given axes (e.g. <c>Vec((0, 1))</c> is e0).</summary>
    public static float[] Vec(params (int Axis, float Weight)[] parts)
    {
        var v = new float[Dims];
        foreach (var (axis, weight) in parts)
        {
            v[axis] = weight;
        }

        var norm = MathF.Sqrt(v.Sum(x => x * x));
        for (var i = 0; i < v.Length; i++)
        {
            v[i] /= norm;
        }

        return v;
    }

    public async Task<Guid> TenantAsync(string name)
    {
        var tenant = new Tenant(Guid.CreateVersion7(), name, DateTimeOffset.UtcNow);
        await using var scope = PostgresFixture.CreateScope(services, tenant.Id);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync(Ct);
        return tenant.Id;
    }

    /// <summary>A guest with a browser id (the default guestRef kind).</summary>
    public async Task<Guid> GuestAsync(Guid tenantId, string browserId)
    {
        var now = DateTimeOffset.UtcNow;
        var guest = new Guest(Guid.CreateVersion7(), tenantId, now);
        await using var scope = PostgresFixture.CreateScope(services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        db.Guests.Add(guest);
        db.IdentityLinks.Add(new IdentityLink(Guid.CreateVersion7(), tenantId, guest.Id, IdentityKind.BrowserId, browserId, now));
        await db.SaveChangesAsync(Ct);
        return guest.Id;
    }

    /// <summary>An active, in-stock product, with an embedding when <paramref name="embedding"/> is given.</summary>
    public async Task ProductAsync(
        Guid tenantId, string sku, float[]? embedding = null, string? name = null, string[]? categories = null, string? brand = null, decimal price = 50m,
        string? kind = null, string attributes = "{}")
    {
        var now = DateTimeOffset.UtcNow;
        var data = new ProductData
        {
            Sku = sku,
            Name = name ?? "Product " + sku,
            Brand = brand,
            Categories = categories ?? ["misc"],
            Price = price,
            Currency = "EUR",
            Url = $"https://shop.example/p/{sku}",
            ImageUrl = $"https://shop.example/img/{sku}.jpg",
            IsActive = true,
            InStock = true,
            Kind = kind,
            Attributes = attributes,
            ContentHash = sku,
        };
        var product = new Product(Guid.CreateVersion7(), tenantId, "json", data, now);
        await using var scope = PostgresFixture.CreateScope(services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        db.Products.Add(product);
        if (embedding is not null)
        {
            db.ProductEmbeddings.Add(new ProductEmbedding(product.Id, tenantId, "fake", embedding, "hash-" + sku, now));
        }

        await db.SaveChangesAsync(Ct);
    }

    /// <summary>A stored profile, as the profile builder (T3.1) leaves it.</summary>
    public async Task<string> ProfileAsync(Guid tenantId, Guid guestId, float[] embedding, IReadOnlyList<Affinity>? affinities = null, ProfileFilters? filters = null)
    {
        var now = DateTimeOffset.UtcNow;
        var hash = "profile-" + Guid.NewGuid().ToString("N");
        var entry = new GuestProfileEntry(tenantId, guestId, now);
        entry.SetEmbedding(embedding, "fake", "text-" + hash);
        entry.SetContent(filters ?? ProfileFilters.None, affinities ?? [], hash, now);
        await using var scope = PostgresFixture.CreateScope(services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        db.GuestProfiles.Add(entry);
        await db.SaveChangesAsync(Ct);
        return hash;
    }

    /// <summary>Both directions, as the co-purchase job writes them.</summary>
    public async Task CoPurchaseAsync(Guid tenantId, string a, string b, double weight)
    {
        var now = DateTimeOffset.UtcNow;
        await using var scope = PostgresFixture.CreateScope(services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        db.CoPurchases.Add(new CoPurchase(tenantId, a, b, weight, 3, now));
        db.CoPurchases.Add(new CoPurchase(tenantId, b, a, weight, 3, now));
        await db.SaveChangesAsync(Ct);
    }

    public async Task PopularAsync(Guid tenantId, string scope, params (string Sku, double Score)[] items)
    {
        var json = JsonSerializer.Serialize(items.Select(i => new { sku = i.Sku, score = i.Score }));
        await using var serviceScope = PostgresFixture.CreateScope(services, tenantId);
        var db = serviceScope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        db.PopularItems.Add(new PopularItems(tenantId, scope, json, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync(Ct);
    }

    /// <summary>Runs one SQL statement (e.g. a stock change) on the test database.</summary>
    public async Task ExecuteAsync(string sql, params object[] parameters)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var parameter in parameters)
        {
            command.Parameters.AddWithValue(parameter);
        }

        await command.ExecuteNonQueryAsync(Ct);
    }

    /// <summary>The session-cache rows (L2) of one guest: their keys.</summary>
    public async Task<IReadOnlyList<string>> CacheKeysOfAsync(Guid tenantId, Guid guestId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("SELECT key FROM cache_entry WHERE key LIKE $1 AND expires_at > now() ORDER BY key", connection);
        command.Parameters.AddWithValue($"t:{tenantId:D}:reco:{guestId:N}:%");
        var keys = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            keys.Add(reader.GetString(0));
        }

        return keys;
    }

    public async Task<int> GuestCountAsync(Guid tenantId)
    {
        await using var scope = PostgresFixture.CreateScope(services, tenantId);
        return await scope.ServiceProvider.GetRequiredService<MemorithDbContext>().Guests.CountAsync(Ct);
    }
}
