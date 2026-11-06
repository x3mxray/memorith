namespace Memorith.Core.Recommendations;

/// <summary>
/// Reads a guest's stored profile (<c>guest_profile</c>, written by the Recommendation Builder on
/// <c>MemoryChanged</c>) as the engine's <see cref="GuestProfile"/>. Used by the warm-up handler, the
/// recommendations endpoint and the admin playground. Reads one row by primary key: safe on the read path.
/// </summary>
/// <remarks>Queries run in the caller's tenant scope (the tenant query filter applies) and also filter by
/// <c>tenantId</c> explicitly.</remarks>
public interface IGuestProfileStore
{
    /// <summary>The guest's profile, or null when none has been built (a new guest: popular items only).</summary>
    Task<GuestProfile?> GetAsync(Guid tenantId, Guid guestId, CancellationToken cancellationToken = default);
}
