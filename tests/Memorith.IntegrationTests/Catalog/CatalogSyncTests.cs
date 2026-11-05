using System.Globalization;
using Memorith.Core.Catalog;
using Memorith.Infrastructure.Persistence;
using Memorith.IntegrationTests.Persistence;
using Memorith.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Memorith.IntegrationTests.Catalog;

public class CatalogSyncTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string P(string sku, string description = "An invented scent.", decimal price = 85m, string? olfactoryFamily = "Ambery, Woody") =>
        $$"""
        {"sku":"{{sku}}","name":"Product {{sku}}","brand":"Maison Fictive","categories":["Perfumes"],
         "description":"{{description}}","price":{{price.ToString(CultureInfo.InvariantCulture)}},"currency":"AED","isActive":true
         {{(olfactoryFamily is null ? "" : $",\"olfactoryFamily\":\"{olfactoryFamily}\"")}}}
        """;

    private static string[] Feed(int count) => [.. Enumerable.Range(1, count).Select(i => P($"SYN-{i:000}"))];

    private static async Task<List<(Product Product, ProductEmbedding? Embedding)>> LoadAsync(CatalogSyncTestHost host, Guid tenantId)
    {
        await using var scope = PostgresFixture.CreateScope(host.Services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        var products = await db.Products.AsNoTracking().OrderBy(p => p.Sku).ToListAsync(Ct);
        var embeddings = await db.ProductEmbeddings.AsNoTracking().ToDictionaryAsync(e => e.ProductId, Ct);
        return [.. products.Select(p => (p, embeddings.GetValueOrDefault(p.Id)))];
    }

    [Fact]
    public async Task First_sync_upserts_and_embeds_everything_in_batches_and_a_second_sync_with_no_changes_makes_zero_embedding_calls()
    {
        await using var host = await CatalogSyncTestHost.StartAsync(postgres);
        var tenantId = await host.CreateTenantAsync("catalog-first");
        var generator = new FakeEmbeddingGenerator();
        host.Ai.Generator = generator;
        host.Source.Set(Feed(10));

        var first = await host.Sync.SyncAsync("catalog-first", Ct);

        first.Created.ShouldBe(10);
        first.Embedded.ShouldBe(10);
        first.EmbeddingDeferred.ShouldBe(0);
        generator.ValueCount.ShouldBe(10);
        generator.CallCount.ShouldBe(3, "EmbeddingBatchSize is 4: 4 + 4 + 2");

        var stored = await LoadAsync(host, tenantId);
        stored.Count.ShouldBe(10);
        foreach (var (product, embedding) in stored)
        {
            embedding.ShouldNotBeNull();
            embedding.TenantId.ShouldBe(tenantId);
            embedding.Model.ShouldBe("fake-embedding");
            embedding.Dims.ShouldBe(512);
            embedding.Embedding.Length.ShouldBe(512);
            (await host.CountEnvelopesMentioningAsync(product.Id.ToString())).ShouldBe(1, "one CatalogChanged per created product");
        }

        var callsBefore = generator.CallCount;
        var second = await host.Sync.SyncAsync(tenantId, Ct);

        second.Unchanged.ShouldBe(10);
        second.Upserted.ShouldBe(0);
        second.Embedded.ShouldBe(0);
        generator.CallCount.ShouldBe(callsBefore, "nothing changed, so no embedding call at all");
        foreach (var (product, _) in stored)
        {
            (await host.CountEnvelopesMentioningAsync(product.Id.ToString())).ShouldBe(1, "an unchanged product publishes nothing");
        }
    }

    [Fact]
    public async Task Changing_one_product_re_embeds_only_that_product_and_a_change_outside_the_embedding_text_re_embeds_nothing()
    {
        await using var host = await CatalogSyncTestHost.StartAsync(postgres);
        var tenantId = await host.CreateTenantAsync("catalog-change");
        var generator = new FakeEmbeddingGenerator();
        host.Ai.Generator = generator;
        var feed = Feed(5);
        host.Source.Set(feed);
        await host.Sync.SyncAsync(tenantId, Ct);
        var before = (await LoadAsync(host, tenantId)).ToDictionary(r => r.Product.Sku);

        feed[2] = P("SYN-003", description: "A brand new description.");
        host.Source.Set(feed);
        var values = generator.ValueCount;
        var changed = await host.Sync.SyncAsync(tenantId, Ct);

        changed.Updated.ShouldBe(1);
        changed.Unchanged.ShouldBe(4);
        changed.Embedded.ShouldBe(1);
        (generator.ValueCount - values).ShouldBe(1);
        var after = (await LoadAsync(host, tenantId)).ToDictionary(r => r.Product.Sku);
        after["SYN-003"].Embedding!.TextHash.ShouldNotBe(before["SYN-003"].Embedding!.TextHash);
        after["SYN-003"].Embedding!.Embedding.ToArray().ShouldBe(FakeEmbeddingGenerator.Vector(
            host.Services.GetRequiredService<ProductEmbeddingText>().Build(after["SYN-003"].Product), 512));
        after["SYN-001"].Embedding!.UpdatedAt.ShouldBe(before["SYN-001"].Embedding!.UpdatedAt);
        (await host.CountEnvelopesMentioningAsync(after["SYN-003"].Product.Id.ToString())).ShouldBe(2, "created, then updated");

        // Price is not part of the embedding text: the product is updated, but not re-embedded.
        feed[2] = P("SYN-003", description: "A brand new description.", price: 99m);
        host.Source.Set(feed);
        var calls = generator.CallCount;
        var priced = await host.Sync.SyncAsync(tenantId, Ct);

        priced.Updated.ShouldBe(1);
        priced.Embedded.ShouldBe(0);
        generator.CallCount.ShouldBe(calls);
    }

    [Fact]
    public async Task A_new_embedding_model_re_embeds_every_product()
    {
        await using var host = await CatalogSyncTestHost.StartAsync(postgres);
        var tenantId = await host.CreateTenantAsync("catalog-model");
        host.Source.Set(Feed(3));
        await host.Sync.SyncAsync(tenantId, Ct);

        var next = new FakeEmbeddingGenerator(modelId: "fake-embedding-2");
        host.Ai.Generator = next;
        host.Ai.Model = "fake-embedding-2";
        var result = await host.Sync.SyncAsync(tenantId, Ct);

        result.Unchanged.ShouldBe(3);
        result.Embedded.ShouldBe(3);
        next.ValueCount.ShouldBe(3);
        (await LoadAsync(host, tenantId)).ShouldAllBe(r => r.Embedding!.Model == "fake-embedding-2");
    }

    [Fact]
    public async Task When_the_budget_is_exceeded_products_stay_un_embedded_without_failing_the_sync_and_the_next_run_embeds_them()
    {
        await using var host = await CatalogSyncTestHost.StartAsync(postgres);
        var tenantId = await host.CreateTenantAsync("catalog-budget");
        var exhausted = new BudgetExhaustedEmbeddingGenerator();
        host.Ai.Generator = exhausted;
        host.Source.Set(Feed(10));

        var blocked = await host.Sync.SyncAsync(tenantId, Ct);

        blocked.Created.ShouldBe(10);
        blocked.Embedded.ShouldBe(0);
        blocked.EmbeddingDeferred.ShouldBe(10);
        exhausted.CallCount.ShouldBe(1, "embedding stops for the run at the first budget failure");
        (await LoadAsync(host, tenantId)).ShouldAllBe(r => r.Embedding == null);

        var generator = new FakeEmbeddingGenerator();
        host.Ai.Generator = generator;
        var next = await host.Sync.SyncAsync(tenantId, Ct);

        next.Unchanged.ShouldBe(10);
        next.Embedded.ShouldBe(10);
        generator.ValueCount.ShouldBe(10);
    }

    [Fact]
    public async Task Bad_records_are_counted_and_skipped_and_the_rest_is_stored()
    {
        await using var host = await CatalogSyncTestHost.StartAsync(postgres);
        var tenantId = await host.CreateTenantAsync("catalog-bad");
        host.Source.Set(
            P("SYN-001"),
            """{"name":"no sku"}""",
            """{"sku":"SYN-002","price":"eighty"}""",
            "!unreadable line",
            P("SYN-001", description: "duplicate"),
            P("SYN-003"));

        var result = await host.Sync.SyncAsync(tenantId, Ct);

        result.Created.ShouldBe(2);
        result.Failed.ShouldBe(4);
        (await LoadAsync(host, tenantId)).Select(r => r.Product.Sku).ShouldBe(["SYN-001", "SYN-003"]);
        (await LoadAsync(host, tenantId))[0].Product.Description.ShouldBe("An invented scent.", "the first record of a SKU wins");
    }

    [Fact]
    public async Task By_default_products_missing_from_the_feed_are_kept_as_they_are()
    {
        await using var host = await CatalogSyncTestHost.StartAsync(postgres);
        var tenantId = await host.CreateTenantAsync("catalog-keep");
        host.Source.Set(Feed(3));
        await host.Sync.SyncAsync(tenantId, Ct);

        host.Source.Set(Feed(2));
        var result = await host.Sync.SyncAsync(tenantId, Ct);

        result.Removed.ShouldBe(0);
        var missing = (await LoadAsync(host, tenantId)).Single(r => r.Product.Sku == "SYN-003").Product;
        missing.IsActive.ShouldBe(true);
        missing.RemovedAt.ShouldBeNull();
    }

    [Fact]
    public async Task With_Deactivate_missing_products_become_inactive_with_CatalogChanged_and_come_back_when_the_feed_has_them_again()
    {
        await using var host = await CatalogSyncTestHost.StartAsync(postgres, new Dictionary<string, string?> { ["Catalog:Sync:MissingProducts"] = "Deactivate" });
        var tenantId = await host.CreateTenantAsync("catalog-deactivate");
        host.Source.Set(Feed(4));
        await host.Sync.SyncAsync(tenantId, Ct);

        // A record without an id could be any product, so nothing is deactivated in that run.
        host.Source.Set([.. Feed(2), "!broken"]);
        (await host.Sync.SyncAsync(tenantId, Ct)).Removed.ShouldBe(0);

        // A known SKU whose record failed to map is not "missing".
        host.Source.Set([.. Feed(2), """{"sku":"SYN-003","price":"eighty"}"""]);
        var result = await host.Sync.SyncAsync(tenantId, Ct);

        result.Removed.ShouldBe(1);
        var removed = (await LoadAsync(host, tenantId)).Single(r => r.Product.Sku == "SYN-004").Product;
        removed.IsActive.ShouldBe(false);
        removed.RemovedAt.ShouldNotBeNull();
        (await LoadAsync(host, tenantId)).Single(r => r.Product.Sku == "SYN-003").Product.RemovedAt.ShouldBeNull();
        (await host.CountEnvelopesMentioningAsync(removed.Id.ToString())).ShouldBe(2, "created, then removed");
        (await host.Sync.SyncAsync(tenantId, Ct)).Removed.ShouldBe(0, "already removed");

        host.Source.Set(Feed(4));
        var back = await host.Sync.SyncAsync(tenantId, Ct);

        back.Updated.ShouldBe(1);
        var restored = (await LoadAsync(host, tenantId)).Single(r => r.Product.Sku == "SYN-004").Product;
        restored.IsActive.ShouldBe(true);
        restored.RemovedAt.ShouldBeNull();
    }

    [Fact]
    public async Task Each_tenant_has_its_own_products_and_embeddings()
    {
        await using var host = await CatalogSyncTestHost.StartAsync(postgres);
        var a = await host.CreateTenantAsync("catalog-a");
        var b = await host.CreateTenantAsync("catalog-b");
        host.Source.Set(Feed(2));

        await host.Sync.SyncAsync(a, Ct);
        var second = await host.Sync.SyncAsync(b, Ct);

        second.Created.ShouldBe(2, "the same SKUs are new products for another tenant");
        second.Embedded.ShouldBe(2);
        (await LoadAsync(host, a)).ShouldAllBe(r => r.Product.TenantId == a && r.Embedding!.TenantId == a);
        (await LoadAsync(host, b)).ShouldAllBe(r => r.Product.TenantId == b && r.Embedding!.TenantId == b);
    }

    [Fact]
    public async Task An_unknown_tenant_name_fails()
    {
        await using var host = await CatalogSyncTestHost.StartAsync(postgres);

        await Should.ThrowAsync<InvalidOperationException>(() => host.Sync.SyncAsync("no-such-tenant", Ct));
    }
}
