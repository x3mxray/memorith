using Memorith.Core.Behaviour;
using Memorith.Core.Cdp;
using Memorith.Core.Guests;
using Memorith.Core.Memory;
using Memorith.Core.Verticals;
using Memorith.Infrastructure.Ingestion;
using Memorith.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Memorith.Infrastructure.Cdp;

/// <summary>
/// Loads a guest's memory and projects it through the pack's trait map (<see cref="CdpTraitProjector"/>). Shared by
/// the CDP Sync Worker (T4.2) and the Insights recorder (T4d.9), so CDP and the memory aggregates see the same traits.
/// </summary>
public sealed class GuestTraitProjection(IVerticalPackProvider packs, CdpTraitSettings settings)
{
    /// <summary>
    /// The guest's traits, keys composed with <paramref name="prefix"/> (empty: the pack's trait keys). A refused
    /// personalization or profiling consent projects nothing (§13), and so does a pack without traits.
    /// </summary>
    public async Task<CdpTraitSnapshot> ProjectAsync(Guid tenantId, Guid guestId, string prefix, MemorithDbContext db, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        var refused = await db.Consents.AnyAsync(
            c => c.GuestId == guestId && !c.Granted && (c.Purpose == ConsentPurpose.Personalization || c.Purpose == ConsentPurpose.Profiling),
            cancellationToken).ConfigureAwait(false);
        var pack = packs.Get(tenantId);
        if (refused || pack.CdpTraits.Count == 0)
        {
            return CdpTraitSnapshot.Empty;
        }

        var facts = await db.MemoryFacts.AsNoTracking()
            .Where(f => f.TenantId == tenantId && f.GuestId == guestId && f.Status == FactStatus.Active)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var aggregates = pack.CdpTraits.Any(t => t.Source == CdpTraitSource.Aggregate)
            ? await db.BehaviourAggregates.AsNoTracking().Where(a => a.TenantId == tenantId && a.GuestId == guestId).ToListAsync(cancellationToken).ConfigureAwait(false)
            : [];
        return CdpTraitProjector.Project(facts, aggregates, now, CdpTraitProjectionSettings.For(pack, prefix, settings.HalfLives));
    }
}

/// <summary>The behaviour half-lives the projection decays aggregates with (from <c>Ingestion:Aggregates</c>).</summary>
public sealed record CdpTraitSettings(IReadOnlyDictionary<AffinityDimension, TimeSpan> HalfLives)
{
    /// <summary>Read once from the section the Ingestion role owns, without binding its options again.</summary>
    public static CdpTraitSettings From(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var aggregates = configuration.GetSection("Ingestion:Aggregates").Get<AggregateOptions>() ?? new AggregateOptions();
        return new CdpTraitSettings(new Dictionary<AffinityDimension, TimeSpan>
        {
            [AffinityDimension.Brand] = aggregates.Brand.HalfLife,
            [AffinityDimension.Category] = aggregates.Category.HalfLife,
            [AffinityDimension.Product] = aggregates.Product.HalfLife,
            [AffinityDimension.PriceBand] = aggregates.PriceBand.HalfLife,
        });
    }
}
