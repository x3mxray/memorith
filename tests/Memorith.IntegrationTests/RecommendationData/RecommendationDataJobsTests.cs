using System.Security.Cryptography;
using System.Text;
using Memorith.Core.RecommendationData;
using Memorith.Core.Signals;
using Memorith.Infrastructure.Persistence;
using Memorith.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shouldly;

namespace Memorith.IntegrationTests.RecommendationData;

public class RecommendationDataJobsTests(PostgresFixture postgres)
{
    private const double Tolerance = 1e-6;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static TimeSpan Days(double days) => TimeSpan.FromDays(days);

    /// <summary>
    /// Hand-computed example (MinSupport 2, MaxBasketSize 3, Lookback 180 days). Eligible baskets:
    /// O1 {A,B,C}, O2 {A,B}, O3 {A,B}, O4 {A,C}, O5 {D}, O8 {A,E} (A listed twice). Left out: O6 {A,B,C,D} (4 &gt; 3
    /// products), O7 {A,B} (200 days old), the synthetic guest's {B,C} orders, and a VIEW listing A and B.
    /// n(A)=5, n(B)=3, n(C)=2; support AB=3, AC=2, BC=1 (dropped), AE=1 (dropped).
    /// weight AB = 3/√15, AC = 2/√10.
    /// </summary>
    private static async Task<Guid> SeedCoPurchaseExampleAsync(RecoDataTestHost host, string tenantName)
    {
        var tenantId = await host.CreateTenantAsync(tenantName);
        var guest = await host.CreateGuestAsync(tenantId);
        var other = await host.CreateGuestAsync(tenantId);
        var persona = await host.CreateGuestAsync(tenantId, synthetic: true);

        await host.OrderAsync(tenantId, guest, Days(1), "A", "B", "C");
        await host.OrderAsync(tenantId, guest, Days(10), "A", "B");
        await host.OrderAsync(tenantId, other, Days(20), "A", "B");
        await host.OrderAsync(tenantId, other, Days(30), "A", "C");
        await host.OrderAsync(tenantId, guest, Days(2), "D");
        await host.OrderAsync(tenantId, other, Days(3), "A", "B", "C", "D");
        await host.OrderAsync(tenantId, guest, Days(200), "A", "B");
        await host.OrderAsync(tenantId, other, Days(4), "A", "A", "E");
        await host.OrderAsync(tenantId, persona, Days(1), "B", "C");
        await host.OrderAsync(tenantId, persona, Days(2), "B", "C");
        await host.SignalAsync(tenantId, guest, SignalKind.View, Days(1), new { data = new { items = new[] { new { productId = "A" }, new { productId = "B" } } } });
        return tenantId;
    }

    private static async Task<List<CoPurchase>> CoPurchaseRowsAsync(RecoDataTestHost host, Guid tenantId)
    {
        await using var scope = PostgresFixture.CreateScope(host.Services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        return await db.CoPurchases.AsNoTracking().OrderBy(c => c.ProductA).ThenBy(c => c.ProductB).ToListAsync(Ct);
    }

    private static async Task<List<(string Scope, string Items, DateTimeOffset ComputedAt)>> PopularRowsAsync(RecoDataTestHost host, Guid tenantId)
    {
        await using var scope = PostgresFixture.CreateScope(host.Services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        var rows = await db.PopularItems.AsNoTracking().OrderBy(p => p.Scope).ToListAsync(Ct);
        return [.. rows.Select(r => (r.Scope, r.Items, r.ComputedAt))];
    }

    private static async Task<PopularItemList?> PopularAsync(RecoDataTestHost host, Guid tenantId, string scope, int limit = 100)
    {
        await using var serviceScope = PostgresFixture.CreateScope(host.Services, tenantId);
        return await serviceScope.ServiceProvider.GetRequiredService<IPopularItemsStore>().GetAsync(tenantId, scope, limit, Ct);
    }

    [Fact]
    public async Task Co_purchase_weights_match_the_hand_computed_example_in_both_directions()
    {
        await using var host = await RecoDataTestHost.StartAsync(postgres);
        var tenantId = await SeedCoPurchaseExampleAsync(host, "copurchase-example");

        var result = await host.Jobs.RunAsync("copurchase-example", Ct);

        result.Skipped.ShouldBeFalse();
        result.CoPurchaseRows.ShouldBe(4);
        var rows = await CoPurchaseRowsAsync(host, tenantId);
        rows.Select(r => $"{r.ProductA}->{r.ProductB}:{r.Support}").ShouldBe(["A->B:3", "A->C:2", "B->A:3", "C->A:2"]);
        rows.Single(r => r.ProductA == "A" && r.ProductB == "B").Weight.ShouldBe(3 / Math.Sqrt(15), Tolerance);
        rows.Single(r => r.ProductA == "B" && r.ProductB == "A").Weight.ShouldBe(3 / Math.Sqrt(15), Tolerance);
        rows.Single(r => r.ProductA == "A" && r.ProductB == "C").Weight.ShouldBe(2 / Math.Sqrt(10), Tolerance);
        rows.Single(r => r.ProductA == "C" && r.ProductB == "A").Weight.ShouldBe(2 / Math.Sqrt(10), Tolerance);
        rows.ShouldAllBe(r => r.TenantId == tenantId && r.ComputedAt == RecoDataTestHost.Now);

        await using var scope = PostgresFixture.CreateScope(host.Services, tenantId);
        var store = scope.ServiceProvider.GetRequiredService<ICoPurchaseStore>();
        var neighbours = await store.GetNeighboursAsync(tenantId, "A", 10, Ct);
        neighbours.Select(n => n.Sku).ShouldBe(["B", "C"], "strongest first");
        (await store.GetNeighboursAsync(tenantId, "A", 1, Ct)).Select(n => n.Sku).ShouldBe(["B"]);
        (await store.GetNeighboursAsync(tenantId, "E", 10, Ct)).ShouldBeEmpty("A-E has support 1 < MinSupport");

        var batch = await store.GetNeighboursAsync(tenantId, ["A", "C", "D", "missing"], 1, Ct);
        batch.Keys.Order(StringComparer.Ordinal).ShouldBe(["A", "C"]);
        batch["A"].Single().Sku.ShouldBe("B");
        batch["C"].Single().ShouldBe(new CoPurchaseNeighbour("A", rows.Single(r => r.ProductA == "C").Weight, 2));
    }

    [Fact]
    public async Task Each_product_keeps_only_its_top_neighbours()
    {
        await using var host = await RecoDataTestHost.StartAsync(postgres, new Dictionary<string, string?>
        {
            ["Recommendation:Jobs:CoPurchase:MaxNeighbours"] = "1",
        });
        var tenantId = await SeedCoPurchaseExampleAsync(host, "copurchase-top");

        await host.Jobs.RunAsync(tenantId, Ct);

        var rows = await CoPurchaseRowsAsync(host, tenantId);
        rows.Select(r => $"{r.ProductA}->{r.ProductB}").ShouldBe(["A->B", "B->A", "C->A"], "A keeps B (0.77) over C (0.63); C's only neighbour is A");
    }

    /// <summary>
    /// Weights order 5, add 3, view 1; half-life 7 days; lookback 30 days. Expected scores:
    /// P2 = order 7 days ago (2.5) + add now (3) = 5.5; P4 = same order (2.5) + view now (1) = 3.5;
    /// P1 = view now (1) + view 7 days ago (0.5) = 1.5. P3 (inactive), P5 (removed) and X (not in the catalog) are
    /// left out despite fresh orders; an order of P4 40 days ago and a SEARCH naming P1 do not count.
    /// </summary>
    private static async Task<Guid> SeedPopularExampleAsync(RecoDataTestHost host, string tenantName)
    {
        var tenantId = await host.CreateTenantAsync(tenantName);
        await host.AddProductAsync(tenantId, "P1", ["Shoes", " Running "]);
        await host.AddProductAsync(tenantId, "P2", ["shoes"]);
        await host.AddProductAsync(tenantId, "P3", ["Bags"], isActive: false);
        await host.AddProductAsync(tenantId, "P4", ["Bags"], isActive: null);
        await host.AddProductAsync(tenantId, "P5", ["Bags"], removed: true);
        await host.AddProductAsync(tenantId, "P6", ["Bags"]); // never seen in a signal

        var guest = await host.CreateGuestAsync(tenantId);
        await host.ProductSignalAsync(tenantId, guest, SignalKind.View, TimeSpan.Zero, "P1");
        await host.ProductSignalAsync(tenantId, guest, SignalKind.View, Days(7), "P1");
        await host.OrderAsync(tenantId, guest, Days(7), "P2", "P4");
        await host.ProductSignalAsync(tenantId, guest, SignalKind.Add, TimeSpan.Zero, "P2");
        await host.ProductSignalAsync(tenantId, guest, SignalKind.View, TimeSpan.Zero, "P4");
        await host.OrderAsync(tenantId, guest, TimeSpan.Zero, "P3", "P5", "X");
        await host.OrderAsync(tenantId, guest, Days(40), "P4");
        await host.ProductSignalAsync(tenantId, guest, SignalKind.Search, TimeSpan.Zero, "P1");
        return tenantId;
    }

    [Fact]
    public async Task Popular_items_are_weighted_decayed_and_ranked_globally_and_per_category_without_inactive_products()
    {
        await using var host = await RecoDataTestHost.StartAsync(postgres);
        var tenantId = await SeedPopularExampleAsync(host, "popular-example");

        var result = await host.Jobs.RunAsync(tenantId, Ct);

        result.PopularScopes.ShouldBe(4, "global, shoes, running, bags");
        (await PopularRowsAsync(host, tenantId)).Select(r => r.Scope)
            .ShouldBe(["category:bags", "category:running", "category:shoes", "global"]);

        var global = await PopularAsync(host, tenantId, PopularScope.Global);
        global.ShouldNotBeNull();
        global.ComputedAt.ShouldBe(RecoDataTestHost.Now);
        global.Items.Select(i => i.Sku).ShouldBe(["P2", "P4", "P1"]);
        global.Items.Select(i => i.Score).ToArray().ShouldBe([5.5, 3.5, 1.5], Tolerance);

        var shoes = await PopularAsync(host, tenantId, PopularScope.ForCategory("Shoes"));
        shoes.ShouldNotBeNull();
        shoes.Scope.ShouldBe("category:shoes");
        shoes.Items.Select(i => i.Sku).ShouldBe(["P2", "P1"], "'Shoes' and 'shoes' are one category");

        (await PopularAsync(host, tenantId, PopularScope.ForCategory("running")))!.Items.Select(i => i.Sku).ShouldBe(["P1"]);
        (await PopularAsync(host, tenantId, PopularScope.ForCategory("Bags")))!.Items.Select(i => i.Sku).ShouldBe(["P4"], "P3 inactive, P5 removed, P6 unseen");
        (await PopularAsync(host, tenantId, PopularScope.Global, limit: 2))!.Items.Select(i => i.Sku).ShouldBe(["P2", "P4"]);
        (await PopularAsync(host, tenantId, PopularScope.ForCategory("hats"))).ShouldBeNull();
    }

    [Fact]
    public async Task Tenants_are_isolated()
    {
        await using var host = await RecoDataTestHost.StartAsync(postgres);
        var first = await SeedCoPurchaseExampleAsync(host, "isolated-a");
        await host.AddProductAsync(first, "A", ["Shoes"]);

        // Tenant B has the same SKUs but different orders: only X-Y twice.
        var second = await host.CreateTenantAsync("isolated-b");
        await host.AddProductAsync(second, "A", ["Shoes"]);
        await host.AddProductAsync(second, "X", ["Hats"]);
        var guest = await host.CreateGuestAsync(second);
        await host.OrderAsync(second, guest, Days(1), "X", "Y");
        await host.OrderAsync(second, guest, Days(2), "X", "Y");

        await host.Jobs.RunAsync(second, Ct);
        var secondBefore = await CoPurchaseRowsAsync(host, second);
        var secondPopularBefore = await PopularRowsAsync(host, second);

        var results = await host.Jobs.RunAllAsync(Ct);

        results.Select(r => r.TenantId).ShouldBe([first, second], ignoreOrder: true);
        (await CoPurchaseRowsAsync(host, first)).Select(r => $"{r.ProductA}->{r.ProductB}").ShouldBe(["A->B", "A->C", "B->A", "C->A"]);
        var secondRows = await CoPurchaseRowsAsync(host, second);
        secondRows.Select(r => $"{r.ProductA}->{r.ProductB}:{r.Weight}").ShouldBe(["X->Y:1", "Y->X:1"]);
        secondRows.Select(r => (r.ProductA, r.ProductB, r.Weight)).ShouldBe(secondBefore.Select(r => (r.ProductA, r.ProductB, r.Weight)));
        (await PopularRowsAsync(host, second)).ShouldBe(secondPopularBefore);

        // Each tenant's popular list comes from its own signals only, and a store never reads across tenants.
        (await PopularAsync(host, first, PopularScope.Global))!.Items.Select(i => i.Sku).ShouldBe(["A"]);
        (await PopularAsync(host, second, PopularScope.Global))!.Items.Select(i => i.Sku).ShouldBe(["X"]);
        await using var scope = PostgresFixture.CreateScope(host.Services, second);
        (await scope.ServiceProvider.GetRequiredService<ICoPurchaseStore>().GetNeighboursAsync(first, "A", 10, Ct))
            .ShouldBeEmpty("the tenant query filter hides another tenant's rows");
    }

    [Fact]
    public async Task A_rerun_is_idempotent_and_replaces_stale_rows()
    {
        await using var host = await RecoDataTestHost.StartAsync(postgres);
        var tenantId = await SeedPopularExampleAsync(host, "rerun");
        var guest = await host.CreateGuestAsync(tenantId);
        await host.OrderAsync(tenantId, guest, Days(1), "P1", "P2");
        await host.OrderAsync(tenantId, guest, Days(2), "P1", "P2");

        var first = await host.Jobs.RunAsync(tenantId, Ct);
        var coPurchase = await CoPurchaseRowsAsync(host, tenantId);
        var popular = await PopularRowsAsync(host, tenantId);

        var second = await host.Jobs.RunAsync(tenantId, Ct);

        second.ShouldBe(first);
        (await CoPurchaseRowsAsync(host, tenantId)).Select(r => (r.ProductA, r.ProductB, r.Weight, r.Support, r.ComputedAt))
            .ShouldBe(coPurchase.Select(r => (r.ProductA, r.ProductB, r.Weight, r.Support, r.ComputedAt)));
        (await PopularRowsAsync(host, tenantId)).ShouldBe(popular);

        // A product deactivated since the last run disappears from every list on the next one.
        await using (var scope = PostgresFixture.CreateScope(host.Services, tenantId))
        {
            var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
            (await db.Products.SingleAsync(p => p.Sku == "P2", Ct)).MarkRemoved(RecoDataTestHost.Now);
            await db.SaveChangesAsync(Ct);
        }

        await host.Jobs.RunAsync(tenantId, Ct);
        (await PopularAsync(host, tenantId, PopularScope.Global))!.Items.Select(i => i.Sku).ShouldNotContain("P2");
        (await PopularAsync(host, tenantId, PopularScope.ForCategory("shoes")))!.Items.Select(i => i.Sku).ShouldBe(["P1"]);
    }

    [Fact]
    public async Task A_run_skips_while_another_run_holds_the_tenant_lock()
    {
        await using var host = await RecoDataTestHost.StartAsync(postgres);
        var tenantId = await SeedCoPurchaseExampleAsync(host, "locked");
        var key = BitConverter.ToInt64(SHA256.HashData(Encoding.UTF8.GetBytes($"memorith:reco-data:{tenantId:N}")), 0);

        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        await using (var take = new NpgsqlCommand("SELECT pg_advisory_lock(@key)", connection))
        {
            take.Parameters.AddWithValue("key", key);
            await take.ExecuteScalarAsync(Ct);
        }

        var skipped = await host.Jobs.RunAsync(tenantId, Ct);
        skipped.Skipped.ShouldBeTrue();
        (await CoPurchaseRowsAsync(host, tenantId)).ShouldBeEmpty();

        await using (var release = new NpgsqlCommand("SELECT pg_advisory_unlock(@key)", connection))
        {
            release.Parameters.AddWithValue("key", key);
            await release.ExecuteScalarAsync(Ct);
        }

        (await host.Jobs.RunAsync(tenantId, Ct)).Skipped.ShouldBeFalse();
        (await CoPurchaseRowsAsync(host, tenantId)).Count.ShouldBe(4);
    }
}
