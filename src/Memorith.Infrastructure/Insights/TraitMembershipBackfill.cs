using Memorith.Core.Guests;
using Memorith.Core.Memory;
using Memorith.Core.Tenancy;
using Memorith.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Memorith.Infrastructure.Insights;

/// <summary>What a backfill did for one tenant.</summary>
public sealed record TraitMembershipBackfillResult(Guid TenantId, int Guests, int Recorded, int Unchanged);

/// <summary>
/// Records the segment memberships of every active, non-synthetic guest once (<c>Memorith.Workers backfill-insights</c>),
/// for guests whose memory predates the recorder or a pack change. A new membership starts at the guest's last memory
/// change (the latest update of an active fact, else when the guest was created), the best available estimate of when
/// the guest joined the segment. Memberships already open are kept, so running it twice changes nothing.
/// </summary>
public sealed class TraitMembershipBackfill(IServiceScopeFactory scopes)
{
    /// <summary>Guests read per page.</summary>
    public const int PageSize = 500;

    /// <summary>Backfills the tenant named <paramref name="tenantName"/>, or every tenant when null.</summary>
    public async Task<IReadOnlyList<TraitMembershipBackfillResult>> RunAsync(string? tenantName, CancellationToken cancellationToken = default)
    {
        List<Guid> tenants;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
            tenants = await db.Tenants.Where(t => tenantName == null || t.Name == tenantName).Select(t => t.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        }

        if (tenantName is not null && tenants.Count == 0)
        {
            throw new InvalidOperationException($"No tenant named '{tenantName}'.");
        }

        var results = new List<TraitMembershipBackfillResult>();
        foreach (var tenantId in tenants)
        {
            results.Add(await RunTenantAsync(tenantId, cancellationToken).ConfigureAwait(false));
        }

        return results;
    }

    private async Task<TraitMembershipBackfillResult> RunTenantAsync(Guid tenantId, CancellationToken ct)
    {
        int guests = 0, recorded = 0, unchanged = 0;
        Guid? after = null;
        while (true)
        {
            List<(Guid Id, DateTimeOffset Since)> page;
            await using (var scope = Scope(tenantId))
            {
                var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
                var rows = await db.Guests.AsNoTracking()
                    .Where(g => g.TenantId == tenantId && g.Status == GuestStatus.Active && g.MergedInto == null && !g.IsSynthetic && (after == null || g.Id.CompareTo(after.Value) > 0))
                    .OrderBy(g => g.Id)
                    .Take(PageSize)
                    .Select(g => new
                    {
                        g.Id,
                        g.CreatedAt,
                        LastFact = db.MemoryFacts.Where(f => f.TenantId == tenantId && f.GuestId == g.Id && f.Status == FactStatus.Active).Max(f => (DateTimeOffset?)f.UpdatedAt),
                    })
                    .ToListAsync(ct)
                    .ConfigureAwait(false);
                page = [.. rows.Select(r => (r.Id, r.LastFact ?? r.CreatedAt))];
            }

            if (page.Count == 0)
            {
                break;
            }

            foreach (var (guestId, since) in page)
            {
                await using var scope = Scope(tenantId);
                var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
                var outcome = await scope.ServiceProvider.GetRequiredService<TraitMembershipRecorder>()
                    .RecordAsync(tenantId, guestId, "backfill", db, ct, openedAt: since)
                    .ConfigureAwait(false);
                guests++;
                if (outcome == "recorded")
                {
                    recorded++;
                }
                else
                {
                    unchanged++;
                }
            }

            after = page[^1].Id;
        }

        return new TraitMembershipBackfillResult(tenantId, guests, recorded, unchanged);
    }

    private AsyncServiceScope Scope(Guid tenantId)
    {
        var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().SetTenant(tenantId);
        return scope;
    }
}
