using System.Globalization;
using Memorith.Core.Recommendations;

namespace Memorith.TestKit.Recommendations;

/// <summary>Builders for engine inputs: products, candidates, profiles and a seeded synthetic catalog.</summary>
public static class RecommendationTestData
{
    public static readonly Guid TenantId = Guid.Parse("7a1f0000-0000-4000-8000-000000000001");

    public static readonly DateTimeOffset Now = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);

    public static ProductSnapshot Product(
        string sku,
        string? brand = null,
        string[]? categories = null,
        decimal? price = null,
        decimal? salePrice = null,
        string? name = null,
        bool? isActive = null,
        bool? inStock = null,
        Guid? tenantId = null,
        DateTimeOffset? publishedAt = null,
        DateTimeOffset? removedAt = null,
        string? currency = null,
        Dictionary<string, IReadOnlyList<string>>? attributes = null,
        string? kind = null) => new()
        {
            Kind = kind,
            Id = IdFor(sku, tenantId ?? TenantId),
            TenantId = tenantId ?? TenantId,
            Sku = sku,
            Name = name,
            Brand = brand,
            Categories = categories ?? [],
            Price = price,
            SalePrice = salePrice,
            Currency = currency,
            IsActive = isActive,
            InStock = inStock,
            PublishedAt = publishedAt,
            RemovedAt = removedAt,
            Attributes = attributes ?? new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase),
        };

    public static Candidate Candidate(
        ProductSnapshot product,
        CandidateSource sources = CandidateSource.Vector,
        double? similarity = null,
        double? coPurchase = null,
        ProductRef? anchor = null,
        double? popularity = null) => new()
        {
            Product = product,
            Sources = sources,
            VectorSimilarity = similarity,
            CoPurchaseWeight = coPurchase,
            CoPurchaseAnchor = anchor,
            Popularity = popularity,
        };

    public static GuestProfile Profile(
        ProfileFilters? filters = null,
        IReadOnlyList<Affinity>? affinities = null,
        float[]? embedding = null) => new()
        {
            GuestId = Guid.Parse("9e570000-0000-4000-8000-000000000001"),
            Filters = filters ?? ProfileFilters.None,
            TopAffinities = affinities ?? [],
            Embedding = embedding ?? ReadOnlyMemory<float>.Empty,
            ProfileHash = "profile-hash",
        };

    public static RecommendationRequest Request(
        GuestProfile? profile = null,
        string slot = "home",
        int limit = 10,
        string? contextSku = null,
        RecommendationSettings? settings = null) => new()
        {
            TenantId = TenantId,
            Slot = slot,
            Limit = limit,
            Profile = profile,
            ContextSku = contextSku,
            Settings = settings,
            Now = Now,
        };

    /// <summary>A stable product id per tenant and SKU, so tests can refer to products by SKU.</summary>
    public static Guid IdFor(string sku, Guid tenantId)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{tenantId:N}/{sku}"));
        return new Guid(bytes.AsSpan(0, 16));
    }

    /// <summary>
    /// A seeded synthetic catalog for benchmarks and engine tests: <paramref name="count"/> products over a few
    /// brands, categories and attribute values, each with a random unit embedding of <paramref name="dimensions"/>.
    /// </summary>
    public static SyntheticCatalog Synthetic(int count, int dimensions = 512, int seed = 42)
    {
        string[] brands = ["Aurel", "Brisa", "Cedar & Co", "Dune", "Ember", "Fjord", "Gala", "Halo"];
        string[] categories = ["Fragrance", "Eau de Parfum", "Eau de Toilette", "Gift Sets", "Body", "Candles"];
        string[] families = ["Ambery", "Floral", "Woody", "Citrus", "Fresh", "Gourmand"];
        string[] sizes = ["30ml", "50ml", "100ml"];
        var random = new Random(seed);
        var products = new List<(ProductSnapshot, float[])>(count);
        for (var i = 0; i < count; i++)
        {
            var sku = "SKU-" + i.ToString("D5", CultureInfo.InvariantCulture);
            var product = Product(
                sku,
                brand: brands[random.Next(brands.Length)],
                categories: [categories[0], categories[1 + random.Next(categories.Length - 1)]],
                price: Math.Round((decimal)(20 + (random.NextDouble() * 280)), 2),
                salePrice: random.NextDouble() < 0.2 ? Math.Round((decimal)(15 + (random.NextDouble() * 200)), 2) : null,
                name: $"Product {i}",
                isActive: random.NextDouble() < 0.97 ? null : false,
                inStock: random.NextDouble() < 0.95 ? null : false,
                publishedAt: Now.AddDays(-random.Next(0, 365)),
                currency: "USD",
                attributes: new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["olfactoryFamily"] = [families[random.Next(families.Length)]],
                    ["size"] = [sizes[random.Next(sizes.Length)]],
                    ["material"] = [random.NextDouble() < 0.1 ? "Leather" : "Glass"],
                });
            products.Add((product, RandomUnitVector(random, dimensions)));
        }

        return new SyntheticCatalog(products, RandomUnitVector(random, dimensions));
    }

    public static float[] RandomUnitVector(Random random, int dimensions)
    {
        ArgumentNullException.ThrowIfNull(random);
        var vector = new float[dimensions];
        double norm = 0;
        for (var i = 0; i < dimensions; i++)
        {
            vector[i] = (float)((random.NextDouble() * 2) - 1);
            norm += vector[i] * vector[i];
        }

        var scale = (float)(1 / Math.Sqrt(norm));
        for (var i = 0; i < dimensions; i++)
        {
            vector[i] *= scale;
        }

        return vector;
    }
}

/// <summary>A synthetic catalog plus a profile embedding drawn from the same distribution.</summary>
public sealed record SyntheticCatalog(IReadOnlyList<(ProductSnapshot Product, float[] Embedding)> Products, float[] ProfileEmbedding);
