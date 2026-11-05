using Memorith.Core.Signals;
using Memorith.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Memorith.IntegrationTests.Persistence;

public class SignalWriterTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Writing_the_same_event_twice_stores_exactly_one_row()
    {
        await using var services = await postgres.CreateMigratedServicesAsync();
        var (tenantId, guestId) = await TestData.SeedTenantWithGuestAsync(services, "dedupe");

        SignalWriteResult first;
        SignalWriteResult second;
        await using (var scope = PostgresFixture.CreateScope(services, tenantId))
        {
            first = await scope.ServiceProvider.GetRequiredService<ISignalWriter>()
                .WriteAsync(TestData.Signal(tenantId, guestId, "evt-1"), Ct);
        }

        await using (var scope = PostgresFixture.CreateScope(services, tenantId))
        {
            // Same tenant and event id, different signal id and time: a redelivery.
            second = await scope.ServiceProvider.GetRequiredService<ISignalWriter>()
                .WriteAsync(TestData.Signal(tenantId, guestId, "evt-1", TestData.Now.AddMinutes(-5)), Ct);
        }

        first.Inserted.ShouldBeTrue();
        second.Inserted.ShouldBeFalse();
        second.SignalId.ShouldBe(first.SignalId);
        (await CountSignalsAsync(services, tenantId, "evt-1")).ShouldBe(1);
    }

    [Fact]
    public async Task The_same_event_id_in_two_tenants_is_two_signals()
    {
        await using var services = await postgres.CreateMigratedServicesAsync();
        var (tenantA, guestA) = await TestData.SeedTenantWithGuestAsync(services, "a");
        var (tenantB, guestB) = await TestData.SeedTenantWithGuestAsync(services, "b");

        await using (var scope = PostgresFixture.CreateScope(services, tenantA))
        {
            (await scope.ServiceProvider.GetRequiredService<ISignalWriter>()
                .WriteAsync(TestData.Signal(tenantA, guestA, "shared"), Ct)).Inserted.ShouldBeTrue();
        }

        await using (var scope = PostgresFixture.CreateScope(services, tenantB))
        {
            (await scope.ServiceProvider.GetRequiredService<ISignalWriter>()
                .WriteAsync(TestData.Signal(tenantB, guestB, "shared"), Ct)).Inserted.ShouldBeTrue();
        }

        (await CountSignalsAsync(services, tenantA, "shared")).ShouldBe(1);
        (await CountSignalsAsync(services, tenantB, "shared")).ShouldBe(1);
    }

    [Fact]
    public async Task Concurrent_duplicates_store_exactly_one_row()
    {
        await using var services = await postgres.CreateMigratedServicesAsync();
        var (tenantId, guestId) = await TestData.SeedTenantWithGuestAsync(services, "concurrent");

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            await using var scope = PostgresFixture.CreateScope(services, tenantId);
            return await scope.ServiceProvider.GetRequiredService<ISignalWriter>()
                .WriteAsync(TestData.Signal(tenantId, guestId, "evt-race"), Ct);
        }));

        results.Count(r => r.Inserted).ShouldBe(1);
        results.Select(r => r.SignalId).Distinct().Count().ShouldBe(1);
        (await CountSignalsAsync(services, tenantId, "evt-race")).ShouldBe(1);
    }

    [Fact]
    public async Task A_rolled_back_caller_transaction_releases_the_event_id()
    {
        await using var services = await postgres.CreateMigratedServicesAsync();
        var (tenantId, guestId) = await TestData.SeedTenantWithGuestAsync(services, "rollback");

        await using (var scope = PostgresFixture.CreateScope(services, tenantId))
        {
            var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync(Ct);
            (await scope.ServiceProvider.GetRequiredService<ISignalWriter>()
                .WriteAsync(TestData.Signal(tenantId, guestId, "evt-rb"), Ct)).Inserted.ShouldBeTrue();
            await transaction.RollbackAsync(Ct);
        }

        (await CountSignalsAsync(services, tenantId, "evt-rb")).ShouldBe(0);

        await using (var scope = PostgresFixture.CreateScope(services, tenantId))
        {
            (await scope.ServiceProvider.GetRequiredService<ISignalWriter>()
                .WriteAsync(TestData.Signal(tenantId, guestId, "evt-rb"), Ct)).Inserted.ShouldBeTrue();
        }

        (await CountSignalsAsync(services, tenantId, "evt-rb")).ShouldBe(1);
    }

    [Fact]
    public async Task Writing_a_signal_for_another_tenant_is_refused()
    {
        await using var services = await postgres.CreateMigratedServicesAsync();
        var (tenantA, _) = await TestData.SeedTenantWithGuestAsync(services, "a");
        var (tenantB, guestB) = await TestData.SeedTenantWithGuestAsync(services, "b");

        await using var scope = PostgresFixture.CreateScope(services, tenantA);
        var writer = scope.ServiceProvider.GetRequiredService<ISignalWriter>();

        await Should.ThrowAsync<InvalidOperationException>(() => writer.WriteAsync(TestData.Signal(tenantB, guestB, "evt-x"), Ct));
        (await CountSignalsAsync(services, tenantB, "evt-x")).ShouldBe(0);
    }

    private static async Task<int> CountSignalsAsync(IServiceProvider services, Guid tenantId, string eventId)
    {
        await using var scope = PostgresFixture.CreateScope(services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        return await db.Signals.CountAsync(s => s.EventId == eventId, Ct);
    }
}
