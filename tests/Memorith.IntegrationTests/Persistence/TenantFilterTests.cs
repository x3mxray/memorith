using Memorith.Core.Guests;
using Memorith.Core.Signals;
using Memorith.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Memorith.IntegrationTests.Persistence;

public class TenantFilterTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_tenant_cannot_see_another_tenants_guests_or_signals()
    {
        await using var services = await postgres.CreateMigratedServicesAsync();
        var (tenantA, guestA) = await TestData.SeedTenantWithGuestAsync(services, "a");
        var (tenantB, guestB) = await TestData.SeedTenantWithGuestAsync(services, "b");
        await using (var scope = PostgresFixture.CreateScope(services, tenantB))
        {
            await scope.ServiceProvider.GetRequiredService<ISignalWriter>()
                .WriteAsync(TestData.Signal(tenantB, guestB, "b-only"), Ct);
        }

        await using (var scope = PostgresFixture.CreateScope(services, tenantA))
        {
            var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();

            (await db.Guests.Select(g => g.Id).ToListAsync(Ct)).ShouldBe([guestA]);
            (await db.Guests.FirstOrDefaultAsync(g => g.Id == guestB, Ct)).ShouldBeNull();
            (await db.Signals.AnyAsync(Ct)).ShouldBeFalse();
        }

        await using (var scope = PostgresFixture.CreateScope(services, tenantB))
        {
            var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();

            (await db.Guests.Select(g => g.Id).ToListAsync(Ct)).ShouldBe([guestB]);
            (await db.Signals.CountAsync(Ct)).ShouldBe(1);
        }
    }

    [Fact]
    public async Task Without_a_tenant_filtered_queries_return_nothing_unless_the_filter_is_ignored_explicitly()
    {
        await using var services = await postgres.CreateMigratedServicesAsync();
        await TestData.SeedTenantWithGuestAsync(services, "a");
        await TestData.SeedTenantWithGuestAsync(services, "b");

        await using var scope = PostgresFixture.CreateScope(services, tenantId: null);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();

        (await db.Guests.CountAsync(Ct)).ShouldBe(0);
        (await db.Guests.IgnoreQueryFilters([MemorithDbContext.TenantFilter]).CountAsync(Ct)).ShouldBe(2);
    }

    [Fact]
    public async Task Saving_an_entity_for_another_tenant_is_refused()
    {
        await using var services = await postgres.CreateMigratedServicesAsync();
        var (tenantA, _) = await TestData.SeedTenantWithGuestAsync(services, "a");
        var (tenantB, _) = await TestData.SeedTenantWithGuestAsync(services, "b");

        await using var scope = PostgresFixture.CreateScope(services, tenantA);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        db.Guests.Add(new Guest(Guid.CreateVersion7(), tenantB, TestData.Now));

        await Should.ThrowAsync<InvalidOperationException>(() => db.SaveChangesAsync(Ct));
    }

    [Fact]
    public async Task Enums_are_stored_as_snake_case_text_and_email_identities_as_hashes()
    {
        await using var services = await postgres.CreateMigratedServicesAsync();
        var (tenantId, guestId) = await TestData.SeedTenantWithGuestAsync(services, "a");

        await using var scope = PostgresFixture.CreateScope(services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        db.IdentityLinks.Add(new IdentityLink(Guid.CreateVersion7(), tenantId, guestId, IdentityKind.CdpGuestRef, "cdp-123", TestData.Now));
        db.IdentityLinks.Add(new IdentityLink(Guid.CreateVersion7(), tenantId, guestId, new IdentityKind("email"), EmailHash.Compute(" Shopper@Example.com "), TestData.Now));
        db.Consents.Add(new Consent(Guid.CreateVersion7(), tenantId, guestId, ConsentPurpose.Personalization, granted: true, "cmp", TestData.Now));
        await db.SaveChangesAsync(Ct);

        var kinds = await db.Database
            .SqlQuery<string>($"SELECT kind || ':' || value AS \"Value\" FROM identity_link ORDER BY kind")
            .ToListAsync(Ct);
        kinds.ShouldBe(["cdp_guest_ref:cdp-123", "email:" + EmailHash.Compute("shopper@example.com")]);

        var status = await db.Database.SqlQuery<string>($"SELECT status AS \"Value\" FROM guest").SingleAsync(Ct);
        status.ShouldBe("active");

        var linked = await db.IdentityLinks.SingleAsync(l => l.Kind == IdentityKind.CdpGuestRef, Ct);
        linked.GuestId.ShouldBe(guestId);
    }
}
