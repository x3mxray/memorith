using System.Text.Json;
using Memorith.Core.Catalog;
using Memorith.Core.Tenancy;
using Memorith.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Memorith.IntegrationTests.Persistence;

public class ProductPersistenceTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ProductData Map(string json)
    {
        var options = new CatalogOptions();
        options.Split.Fields.Add("olfactoryFamily");
        using var document = JsonDocument.Parse(json);
        return new CatalogFieldMapper(options).Map(document.RootElement).Product.ShouldNotBeNull();
    }

    private static async Task<Guid> SeedTenantAsync(IServiceProvider services, string name)
    {
        var tenant = new Tenant(Guid.CreateVersion7(), name, TestData.Now);
        await using var scope = PostgresFixture.CreateScope(services, tenant.Id);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync(Ct);
        return tenant.Id;
    }

    private static async Task AddAsync(IServiceProvider services, Guid tenantId, params ProductData[] products)
    {
        await using var scope = PostgresFixture.CreateScope(services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        foreach (var product in products)
        {
            db.Products.Add(new Product(Guid.CreateVersion7(), tenantId, "json", product, TestData.Now));
        }

        await db.SaveChangesAsync(Ct);
    }

    [Fact]
    public async Task A_mapped_product_round_trips_with_typed_columns_and_jsonb_attributes()
    {
        await using var services = await postgres.CreateMigratedServicesAsync();
        var tenantId = await SeedTenantAsync(services, "catalog");
        var data = Map("""
            {"sku": "SYN-1", "name": "Amber", "categories": ["Perfumes", "Unisex"], "price": "120.50", "isActive": true,
             "olfactoryFamily": "Ambery, Woody", "searchKeywords": "عطر"}
            """);
        await AddAsync(services, tenantId, data);

        await using var scope = PostgresFixture.CreateScope(services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        var product = await db.Products.SingleAsync(p => p.Sku == "SYN-1", Ct);

        product.Name.ShouldBe("Amber");
        product.Categories.ShouldBe(["Perfumes", "Unisex"]);
        product.Price.ShouldBe(120.5m);
        product.IsActive.ShouldBe(true);
        product.InStock.ShouldBeNull();
        product.ContentHash.ShouldBe(data.ContentHash);
        JsonDocument.Parse(product.Attributes).RootElement.GetProperty("searchKeywords").GetString().ShouldBe("عطر");

        // Attribute filters go through jsonb containment (served by the GIN index).
        var filter = """{"olfactoryFamily": ["Ambery"]}""";
        var ambery = await db.Database
            .SqlQuery<string>($"SELECT sku AS \"Value\" FROM product WHERE attributes @> {filter}::jsonb")
            .ToListAsync(Ct);
        ambery.ShouldBe(["SYN-1"]);
    }

    [Fact]
    public async Task Sku_is_unique_per_tenant_but_not_across_tenants()
    {
        await using var services = await postgres.CreateMigratedServicesAsync();
        var first = await SeedTenantAsync(services, "first");
        var second = await SeedTenantAsync(services, "second");
        var data = Map("""{"sku": "SAME"}""");

        await AddAsync(services, first, data);
        await AddAsync(services, second, data);

        await Should.ThrowAsync<DbUpdateException>(() => AddAsync(services, first, data));
    }

    [Fact]
    public async Task Products_are_filtered_by_tenant()
    {
        await using var services = await postgres.CreateMigratedServicesAsync();
        var first = await SeedTenantAsync(services, "first");
        var second = await SeedTenantAsync(services, "second");
        await AddAsync(services, first, Map("""{"sku": "F-1"}"""));
        await AddAsync(services, second, Map("""{"sku": "S-1"}"""), Map("""{"sku": "S-2"}"""));

        await using var scope = PostgresFixture.CreateScope(services, first);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        (await db.Products.Select(p => p.Sku).ToListAsync(Ct)).ShouldBe(["F-1"]);
        (await db.Products.IgnoreQueryFilters([MemorithDbContext.TenantFilter]).CountAsync(Ct)).ShouldBe(3);
    }

    [Fact]
    public async Task The_product_table_has_the_unique_key_and_a_gin_index_on_attributes()
    {
        await using var services = await postgres.CreateMigratedServicesAsync();
        await using var scope = PostgresFixture.CreateScope(services, tenantId: null);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();

        var indexes = await db.Database
            .SqlQuery<string>($"SELECT indexdef AS \"Value\" FROM pg_indexes WHERE tablename = 'product'")
            .ToListAsync(Ct);

        indexes.ShouldContain(i => i.Contains("UNIQUE") && i.Contains("(tenant_id, sku)"));
        indexes.ShouldContain(i => i.Contains("USING gin (attributes)"));
    }
}
