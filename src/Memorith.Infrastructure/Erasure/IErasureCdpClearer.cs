using Memorith.Core.Guests;
using Memorith.Infrastructure.Persistence;

namespace Memorith.Infrastructure.Erasure;

/// <summary>
/// The CDP half of an erasure (T5.1, ADR-0018): clears the <c>memory*</c> traits Memorith wrote for a guest. Registered by
/// the CdpSync role (<c>AddMemorithCdpSync</c>); without it the erasure records <see cref="ErasureCdpOutcome.NotConfigured"/>.
/// </summary>
public interface IErasureCdpClearer
{
    /// <summary>
    /// Clears the traits of <paramref name="guestIds"/> (<paramref name="guestId"/>, the erased guest, and the guests merged
    /// into it) on every sink of the
    /// tenant, reading the targets and the synced keys from <paramref name="db"/> before the erasure deletes them. Never
    /// throws on a CDP failure: it returns <see cref="ErasureCdpOutcome.Pending"/> with an error instead.
    /// </summary>
    Task<ErasureCdpResult> ClearAsync(Guid tenantId, Guid guestId, IReadOnlyCollection<Guid> guestIds, MemorithDbContext db, CancellationToken cancellationToken);
}

/// <summary>What clearing CDP did; <see cref="ErasureCdpOutcome.Pending"/> with <see cref="Error"/> is a failed attempt.</summary>
public sealed record ErasureCdpResult(ErasureCdpOutcome Outcome, string? Error = null);
