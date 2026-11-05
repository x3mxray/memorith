using Memorith.Core.Guests;

namespace Memorith.Core.Intake;

/// <summary>
/// The consent gate at intake (architecture §13): an event for a guest without <c>personalization</c>
/// consent is dropped before anything about it is stored, including the guest itself.
/// </summary>
/// <remarks>
/// The real source of consent (which CMP, where it is recorded) is open (blocker B3). Until then the
/// configured stub trusts the consent state the caller sends with the event.
/// </remarks>
public interface IConsentProvider
{
    ValueTask<bool> IsGrantedAsync(ConsentQuery query, CancellationToken cancellationToken = default);
}

/// <summary>What the gate is asked about one event.</summary>
/// <param name="TenantId">The caller's tenant.</param>
/// <param name="GuestRefKind">The kind of the event's guest reference.</param>
/// <param name="GuestRef">The event's guest reference (browser id, CDP guest ref, ...).</param>
/// <param name="Purpose">The purpose the event would be used for.</param>
/// <param name="StatedByCaller">The consent the caller sent with the event for <paramref name="Purpose"/>, or null when it sent none.</param>
public sealed record ConsentQuery(
    Guid TenantId,
    IdentityKind GuestRefKind,
    string GuestRef,
    ConsentPurpose Purpose,
    bool? StatedByCaller);
