using Memorith.Core.Memory;
using Memorith.Infrastructure.Persistence;
using Memorith.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Memorith.IntegrationTests.Memory;

public class MemoryFactPersistenceTests(PostgresFixture postgres)
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_fact_and_its_audit_round_trip_with_embedding_value_and_signal_ids()
    {
        await using var services = await postgres.CreateMigratedServicesAsync();
        var (tenantId, guestId) = await TestData.SeedTenantWithGuestAsync(services, "a");
        var embedding = UnitVector(axis: 7);
        var signals = new[] { Guid.CreateVersion7(), Guid.CreateVersion7() };
        var fact = ActiveFact(tenantId, guestId, embedding);

        await using (var scope = PostgresFixture.CreateScope(services, tenantId))
        {
            var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
            db.MemoryFacts.Add(fact);
            db.FactAudits.Add(FactAudit.For(fact, FactAuditAction.Add, null, FactActors.Model("fake", "extraction.v1"), signals, T0));
            await db.SaveChangesAsync(Ct);
        }

        await using (var scope = PostgresFixture.CreateScope(services, tenantId))
        {
            var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
            var loaded = await db.MemoryFacts.SingleAsync(Ct);
            loaded.Status.ShouldBe(FactStatus.Active);
            loaded.Type.ShouldBe(FactType.Preference);
            loaded.Embedding!.Value.ToArray().ShouldBe(embedding);
            loaded.Value.ShouldBe("""{"brand": "Nike"}""");
            loaded.ValidFrom.ShouldBe(T0);

            var audit = await db.FactAudits.SingleAsync(Ct);
            audit.SignalIds.ShouldBe(signals);
            audit.Actor.ShouldBe("fake/extraction.v1");
            audit.Before.ShouldBeNull();

            var status = await db.Database
                .SqlQuery<string>($"SELECT status AS \"Value\" FROM memory_fact")
                .SingleAsync(Ct);
            status.ShouldBe("active");
        }
    }

    [Fact]
    public async Task Facts_and_audits_are_tenant_filtered()
    {
        await using var services = await postgres.CreateMigratedServicesAsync();
        var (tenantA, guestA) = await TestData.SeedTenantWithGuestAsync(services, "a");
        var (tenantB, _) = await TestData.SeedTenantWithGuestAsync(services, "b");
        await using (var scope = PostgresFixture.CreateScope(services, tenantA))
        {
            var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
            var fact = ActiveFact(tenantA, guestA, UnitVector(0));
            db.MemoryFacts.Add(fact);
            db.FactAudits.Add(FactAudit.For(fact, FactAuditAction.Add, null, FactActors.System("test"), [], T0));
            await db.SaveChangesAsync(Ct);
        }

        await using (var scope = PostgresFixture.CreateScope(services, tenantB))
        {
            var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
            (await db.MemoryFacts.AnyAsync(Ct)).ShouldBeFalse();
            (await db.FactAudits.AnyAsync(Ct)).ShouldBeFalse();

            db.MemoryFacts.Add(ActiveFact(tenantA, guestA, UnitVector(1)));
            await Should.ThrowAsync<InvalidOperationException>(() => db.SaveChangesAsync(Ct));
        }
    }

    [Fact]
    public async Task The_hnsw_cosine_index_and_the_guest_status_index_exist_and_cosine_search_works()
    {
        await using var services = await postgres.CreateMigratedServicesAsync();
        var (tenantId, guestId) = await TestData.SeedTenantWithGuestAsync(services, "a");
        var near = ActiveFact(tenantId, guestId, UnitVector(3));
        var far = ActiveFact(tenantId, guestId, UnitVector(300));

        await using var scope = PostgresFixture.CreateScope(services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        db.MemoryFacts.AddRange(near, far);
        await db.SaveChangesAsync(Ct);

        var indexes = await db.Database
            .SqlQuery<string>($"SELECT indexdef AS \"Value\" FROM pg_indexes WHERE tablename = 'memory_fact'")
            .ToListAsync(Ct);
        indexes.ShouldContain(d => d.Contains("USING hnsw (embedding vector_cosine_ops)", StringComparison.Ordinal));
        indexes.ShouldContain(d => d.Contains("(tenant_id, guest_id, status)", StringComparison.Ordinal));

        var query = new Pgvector.Vector(UnitVector(3));
        var nearest = await db.Database
            .SqlQuery<Guid>($"""
                SELECT id AS "Value" FROM memory_fact
                WHERE tenant_id = {tenantId} AND guest_id = {guestId} AND status = 'active'
                ORDER BY embedding <=> {query}
                LIMIT 1
                """)
            .SingleAsync(Ct);
        nearest.ShouldBe(near.Id);
    }

    private static MemoryFact ActiveFact(Guid tenantId, Guid guestId, float[] embedding)
    {
        var fact = MemoryFact.CreateCandidate(
            Guid.CreateVersion7(),
            tenantId,
            guestId,
            FactType.Preference,
            "brand",
            "prefers",
            """{"brand": "Nike"}""",
            "Prefers Nike running shoes",
            0.82,
            FactSource.Extraction,
            T0);
        fact.SetEmbedding(embedding, T0);
        fact.Validate(T0);
        fact.Activate(T0);
        return fact;
    }

    private static float[] UnitVector(int axis)
    {
        var vector = new float[MemoryFact.EmbeddingDimensions];
        vector[axis] = 1f;
        return vector;
    }
}
