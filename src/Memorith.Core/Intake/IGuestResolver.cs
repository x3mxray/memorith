using Memorith.Core.Guests;

namespace Memorith.Core.Intake;

/// <summary>
/// Maps an external guest reference to the internal guest id at intake, creating the guest and its
/// <see cref="IdentityLink"/> on first sight. Joins the caller's open transaction.
/// </summary>
/// <remarks>
/// Only the event's primary reference is resolved here. Linking further identities (the identifiers of an
/// IDENTITY event) and merging guests belong to the Ingestion Worker (T2.2). <c>value</c> is the stored form: a
/// hashed provider's reference is hashed by the caller (<see cref="IdentityProvider.StoredValue"/>).
/// </remarks>
public interface IGuestResolver
{
    Task<GuestResolution> ResolveAsync(Guid tenantId, IdentityKind kind, string value, DateTimeOffset at, CancellationToken cancellationToken = default);
}

/// <param name="GuestId">The guest the reference belongs to (the merge target when the guest was merged).</param>
/// <param name="Status">That guest's status; intake drops events for guests that are being or have been erased.</param>
/// <param name="Created">True when this call created the guest.</param>
public readonly record struct GuestResolution(Guid GuestId, GuestStatus Status, bool Created);
