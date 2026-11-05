using Memorith.Core.Guests;
using Memorith.Core.Intake;
using Microsoft.EntityFrameworkCore;

namespace Memorith.Infrastructure.Persistence;

/// <summary>
/// Looks a guest up by one external reference without creating anything (the Memory API). Follows one merge
/// hop, as <see cref="GuestResolver"/> does.
/// </summary>
internal sealed class GuestFinder(MemorithDbContext db) : IGuestFinder
{
    public async Task<GuestResolution?> FindAsync(Guid tenantId, IdentityKind kind, string value, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        var guest = await (
                from link in db.IdentityLinks.AsNoTracking()
                join g in db.Guests.AsNoTracking() on link.GuestId equals g.Id
                where link.TenantId == tenantId && g.TenantId == tenantId && link.Kind == kind && link.Value == trimmed
                select new { g.Id, g.Status, g.MergedInto })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (guest is null)
        {
            return null;
        }

        if (guest.MergedInto is not { } targetId)
        {
            return new GuestResolution(guest.Id, guest.Status, Created: false);
        }

        var target = await db.Guests.AsNoTracking()
            .Where(g => g.TenantId == tenantId && g.Id == targetId)
            .Select(g => new { g.Id, g.Status })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        return target is null ? null : new GuestResolution(target.Id, target.Status, Created: false);
    }
}
