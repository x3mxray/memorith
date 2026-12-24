using Memorith.Core.Guests;
using Memorith.Core.Insights;
using Memorith.Core.Verticals;
using Memorith.Infrastructure.Cdp;
using Memorith.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Memorith.Infrastructure.Insights;

/// <summary>
/// Keeps <c>trait_membership</c> in step with a guest's projected traits (T4d.9): the same projection the CDP Sync Worker
/// sends (<see cref="GuestTraitProjection"/>), turned into segments (<see cref="TraitSegments"/>). A segment the guest
/// left is closed at <c>now</c>; a segment they joined is opened. Runs in the guest's partition, inside the
/// <c>MemoryChanged</c> handler's transaction (shared with the profile update and the CDP sync).
/// </summary>
/// <remarks>
/// Synthetic (persona) guests are never recorded. A merged, erasing or erased guest has all its memberships closed (the
/// guest it was merged into gets its own <c>MemoryChanged</c>); an erasure then deletes the rows. A refused consent
/// projects nothing, which closes every membership.
/// </remarks>
public sealed class TraitMembershipRecorder(GuestTraitProjection projection, IVerticalPackProvider packs, InsightsTelemetry telemetry, TimeProvider clock)
{
    /// <summary>
    /// Records <paramref name="guestId"/>'s memberships on <paramref name="db"/>; returns the outcome tag. New memberships
    /// begin at <paramref name="openedAt"/> (default now; the backfill passes the guest's last memory change).
    /// </summary>
    public async Task<string> RecordAsync(Guid tenantId, Guid guestId, string trigger, MemorithDbContext db, CancellationToken cancellationToken, DateTimeOffset? openedAt = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        using var activity = InsightsTelemetry.ActivitySource.StartActivity("insights.record");
        activity?.SetTag("memorith.tenant_id", tenantId);
        activity?.SetTag("memorith.guest_id", guestId);
        activity?.SetTag("memorith.insights.trigger", trigger);
        var outcome = await RecordCoreAsync(tenantId, guestId, db, openedAt, cancellationToken).ConfigureAwait(false);
        activity?.SetTag("memorith.insights.outcome", outcome);
        telemetry.Record(outcome, trigger);
        return outcome;
    }

    private async Task<string> RecordCoreAsync(Guid tenantId, Guid guestId, MemorithDbContext db, DateTimeOffset? openedAt, CancellationToken ct)
    {
        var guest = await db.Guests.AsNoTracking().FirstOrDefaultAsync(g => g.Id == guestId && g.TenantId == tenantId, ct).ConfigureAwait(false);
        if (guest is null)
        {
            return "guest_inactive";
        }

        if (guest.IsSynthetic)
        {
            return "synthetic";
        }

        var now = clock.GetUtcNow();
        var open = await db.TraitMemberships
            .Where(m => m.TenantId == tenantId && m.GuestId == guestId && m.ValidTo == null)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        IReadOnlyList<TraitMembership> current = [];
        var active = guest.Status == GuestStatus.Active && guest.MergedInto is null;
        if (active)
        {
            var snapshot = await projection.ProjectAsync(tenantId, guestId, prefix: string.Empty, db, now, ct).ConfigureAwait(false);
            current = TraitSegments.From(snapshot, packs.Get(tenantId).CdpTraits);
        }

        var wanted = current.Select(m => (m.Trait, m.Value)).ToHashSet();
        var changed = false;
        foreach (var row in open.Where(r => !wanted.Contains((r.Trait, r.Value))))
        {
            row.Close(now);
            changed = true;
        }

        var have = open.Select(r => (r.Trait, r.Value)).ToHashSet();
        var start = openedAt is { } at && at < now ? at : now;
        foreach (var membership in current.Where(m => !have.Contains((m.Trait, m.Value))))
        {
            db.TraitMemberships.Add(new TraitMembershipPeriod(Guid.CreateVersion7(), tenantId, guestId, membership.Trait, membership.Value, start));
            changed = true;
        }

        if (!changed)
        {
            return active ? "unchanged" : "guest_inactive";
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return active ? "recorded" : "guest_inactive";
    }
}
