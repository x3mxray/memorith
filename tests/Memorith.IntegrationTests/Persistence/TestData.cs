using Memorith.Core.Guests;
using Memorith.Core.Signals;
using Memorith.Core.Tenancy;
using Memorith.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace Memorith.IntegrationTests.Persistence;

internal static class TestData
{
    public static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    /// <summary>Creates a tenant with one guest and returns their ids.</summary>
    public static async Task<(Guid TenantId, Guid GuestId)> SeedTenantWithGuestAsync(IServiceProvider services, string name)
    {
        var tenant = new Tenant(Guid.CreateVersion7(), name, Now);
        var guest = new Guest(Guid.CreateVersion7(), tenant.Id, Now);

        await using var scope = PostgresFixture.CreateScope(services, tenant.Id);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        db.Tenants.Add(tenant);
        db.Guests.Add(guest);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return (tenant.Id, guest.Id);
    }

    public static Signal Signal(Guid tenantId, Guid guestId, string eventId, DateTimeOffset? occurredAt = null) =>
        new(
            Guid.CreateVersion7(),
            tenantId,
            guestId,
            SignalKind.View,
            eventId,
            source: "api",
            payload: """{"productId":"sku-1"}""",
            occurredAt ?? Now,
            receivedAt: Now);
}
