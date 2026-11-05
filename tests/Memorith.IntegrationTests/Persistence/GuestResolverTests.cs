using Memorith.Core.Guests;
using Memorith.Core.Intake;
using Memorith.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Memorith.IntegrationTests.Persistence;

public class GuestResolverTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Concurrent_first_sightings_of_a_reference_create_exactly_one_guest()
    {
        await using var services = await postgres.CreateMigratedServicesAsync();
        var (tenantId, _) = await TestData.SeedTenantWithGuestAsync(services, "race");

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => ResolveAsync(services, tenantId, "browser-race")));

        results.Select(r => r.GuestId).Distinct().ShouldHaveSingleItem();
        results.Count(r => r.Created).ShouldBe(1);
        await using var scope = PostgresFixture.CreateScope(services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        (await db.Guests.CountAsync(Ct)).ShouldBe(2, "the seeded guest plus one new guest; losers' guests are deleted");
        (await db.IdentityLinks.CountAsync(Ct)).ShouldBe(1);
    }

    [Fact]
    public async Task A_reference_of_a_merged_guest_resolves_to_the_merge_target()
    {
        await using var services = await postgres.CreateMigratedServicesAsync();
        var (tenantId, targetId) = await TestData.SeedTenantWithGuestAsync(services, "merge");
        var source = await ResolveAsync(services, tenantId, "browser-anon");

        await using (var scope = PostgresFixture.CreateScope(services, tenantId))
        {
            var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
            var guest = await db.Guests.SingleAsync(g => g.Id == source.GuestId, Ct);
            guest.MergeInto(targetId);
            await db.SaveChangesAsync(Ct);
        }

        var again = await ResolveAsync(services, tenantId, "browser-anon");
        again.GuestId.ShouldBe(targetId);
        again.Created.ShouldBeFalse();
        again.Status.ShouldBe(GuestStatus.Active);
    }

    private static async Task<GuestResolution> ResolveAsync(IServiceProvider services, Guid tenantId, string browserId)
    {
        await using var scope = PostgresFixture.CreateScope(services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(Ct);
        var result = await scope.ServiceProvider.GetRequiredService<IGuestResolver>()
            .ResolveAsync(tenantId, IdentityKind.BrowserId, browserId, DateTimeOffset.UtcNow, Ct);
        await transaction.CommitAsync(Ct);
        return result;
    }
}
