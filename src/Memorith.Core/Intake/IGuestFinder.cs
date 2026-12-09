using Memorith.Core.Guests;

namespace Memorith.Core.Intake;

/// <summary>
/// Read-only lookup of a guest by one external reference (the Memory API). Unlike <see cref="IGuestResolver"/>
/// it never creates a guest. A merged guest resolves to its merge target.
/// </summary>
public interface IGuestFinder
{
    /// <summary>
    /// The guest <paramref name="value"/> of <paramref name="kind"/> belongs to in the tenant, or null.
    /// <paramref name="value"/> is the stored form (hashed for a hashed provider).
    /// </summary>
    Task<GuestResolution?> FindAsync(Guid tenantId, IdentityKind kind, string value, CancellationToken cancellationToken = default);
}
