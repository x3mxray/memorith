using System.Globalization;
using Memorith.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Memorith.IntegrationTests.Persistence;

public class MigrationTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Migrations_apply_to_an_empty_database()
    {
        await using var services = await postgres.CreateMigratedServicesAsync();
        await using var scope = PostgresFixture.CreateScope(services, tenantId: null);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();

        (await db.Database.GetPendingMigrationsAsync(Ct)).ShouldBeEmpty();
        (await db.Database.GetAppliedMigrationsAsync(Ct)).ShouldNotBeEmpty();

        var extensions = await db.Database
            .SqlQuery<string>($"SELECT extname AS \"Value\" FROM pg_extension")
            .ToListAsync(Ct);
        extensions.ShouldContain("vector");

        var tables = await db.Database
            .SqlQuery<string>($"SELECT tablename AS \"Value\" FROM pg_tables WHERE schemaname = 'public'")
            .ToListAsync(Ct);
        tables.ShouldContain("tenant");
        tables.ShouldContain("guest");
        tables.ShouldContain("identity_link");
        tables.ShouldContain("consent");
        tables.ShouldContain("signal_dedupe");
    }

    [Fact]
    public async Task Signal_is_partitioned_by_month_with_default_current_and_next_partitions()
    {
        await using var services = await postgres.CreateMigratedServicesAsync();
        await using var scope = PostgresFixture.CreateScope(services, tenantId: null);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();

        var kind = await db.Database
            .SqlQuery<string>($"SELECT relkind::text AS \"Value\" FROM pg_class WHERE relname = 'signal'")
            .SingleAsync(Ct);
        kind.ShouldBe("p");

        var partitions = await PartitionsAsync(db);
        var thisMonth = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        partitions.ShouldContain("signal_default");
        partitions.ShouldContain(PartitionName(thisMonth));
        partitions.ShouldContain(PartitionName(thisMonth.AddMonths(1)));
    }

    [Fact]
    public async Task Partition_function_creates_future_months_idempotently_and_rows_land_in_the_right_partition()
    {
        await using var services = await postgres.CreateMigratedServicesAsync();
        var (tenantId, guestId) = await TestData.SeedTenantWithGuestAsync(services, "partitions");

        await using var scope = PostgresFixture.CreateScope(services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();

        var created = await db.Database
            .SqlQuery<string>($"SELECT memorith_create_signal_partition(DATE '2030-01-15') AS \"Value\"")
            .SingleAsync(Ct);
        created.ShouldBe("signal_p2030_01");
        await db.Database.ExecuteSqlAsync($"SELECT memorith_create_signal_partition(DATE '2030-01-01')", Ct);
        await db.Database.ExecuteSqlAsync($"SELECT memorith_ensure_signal_partitions(2)", Ct);
        await db.Database.ExecuteSqlAsync($"SELECT memorith_ensure_signal_partitions(2)", Ct);

        var writer = scope.ServiceProvider.GetRequiredService<Core.Signals.ISignalWriter>();
        await writer.WriteAsync(TestData.Signal(tenantId, guestId, "jan-2030", new DateTimeOffset(2030, 1, 31, 23, 59, 59, TimeSpan.Zero)), Ct);
        await writer.WriteAsync(TestData.Signal(tenantId, guestId, "far-future", new DateTimeOffset(2040, 6, 1, 0, 0, 0, TimeSpan.Zero)), Ct);

        var placement = await db.Database
            .SqlQuery<string>($"SELECT event_id || '=' || tableoid::regclass::text AS \"Value\" FROM signal ORDER BY event_id")
            .ToListAsync(Ct);
        placement.ShouldBe(["far-future=signal_default", "jan-2030=signal_p2030_01"]);
    }

    [Fact]
    public async Task Product_embedding_has_a_512_dimension_vector_with_an_hnsw_cosine_index()
    {
        await using var services = await postgres.CreateMigratedServicesAsync();
        await using var scope = PostgresFixture.CreateScope(services, tenantId: null);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();

        var type = await db.Database
            .SqlQuery<string>($"""
                SELECT format_type(atttypid, atttypmod) AS "Value" FROM pg_attribute
                WHERE attrelid = 'product_embedding'::regclass AND attname = 'embedding'
                """)
            .SingleAsync(Ct);
        type.ShouldBe("vector(512)");

        var index = await db.Database
            .SqlQuery<string>($"SELECT indexdef AS \"Value\" FROM pg_indexes WHERE tablename = 'product_embedding' AND indexname = 'ix_product_embedding_embedding'")
            .SingleAsync(Ct);
        index.ShouldContain("USING hnsw");
        index.ShouldContain("vector_cosine_ops");
    }

    [Fact]
    public async Task Guest_profile_has_a_512_dimension_halfvec_and_a_tenant_guest_primary_key()
    {
        await using var services = await postgres.CreateMigratedServicesAsync();
        await using var scope = PostgresFixture.CreateScope(services, tenantId: null);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();

        var type = await db.Database
            .SqlQuery<string>($"""
                SELECT format_type(atttypid, atttypmod) AS "Value" FROM pg_attribute
                WHERE attrelid = 'guest_profile'::regclass AND attname = 'profile_embedding'
                """)
            .SingleAsync(Ct);
        type.ShouldBe("halfvec(512)");

        var primaryKey = await db.Database
            .SqlQuery<string>($"SELECT indexdef AS \"Value\" FROM pg_indexes WHERE tablename = 'guest_profile' AND indexname = 'pk_guest_profile'")
            .SingleAsync(Ct);
        primaryKey.ShouldContain("(tenant_id, guest_id)");
    }

    [Fact]
    public async Task Running_the_migrator_again_is_a_no_op()
    {
        await using var services = await postgres.CreateMigratedServicesAsync();

        await MemorithDatabaseMigrator.MigrateAsync(services, Ct);

        await using var scope = PostgresFixture.CreateScope(services, tenantId: null);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        (await db.Database.GetPendingMigrationsAsync(Ct)).ShouldBeEmpty();
    }

    private static string PartitionName(DateTime month) =>
        "signal_p" + month.ToString("yyyy_MM", CultureInfo.InvariantCulture);

    private static Task<List<string>> PartitionsAsync(MemorithDbContext db) =>
        db.Database
            .SqlQuery<string>($"""
                SELECT child.relname AS "Value"
                FROM pg_inherits
                JOIN pg_class parent ON parent.oid = pg_inherits.inhparent
                JOIN pg_class child ON child.oid = pg_inherits.inhrelid
                WHERE parent.relname = 'signal'
                """)
            .ToListAsync(Ct);
}
