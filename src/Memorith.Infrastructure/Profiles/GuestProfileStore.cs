using Memorith.Core.Recommendations;
using Memorith.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Memorith.Infrastructure.Profiles;

/// <summary>Reads <c>guest_profile</c> (<see cref="IGuestProfileStore"/>). Scoped, on the scope's <see cref="MemorithDbContext"/>.</summary>
internal sealed class GuestProfileStore(MemorithDbContext db) : IGuestProfileStore
{
    public async Task<GuestProfile?> GetAsync(Guid tenantId, Guid guestId, CancellationToken cancellationToken = default)
    {
        var row = await db.GuestProfiles.AsNoTracking()
            .FirstOrDefaultAsync(p => p.TenantId == tenantId && p.GuestId == guestId, cancellationToken)
            .ConfigureAwait(false);
        return row?.ToProfile();
    }
}
