using Memorith.Core.Guests;
using Memorith.Core.Intake;

namespace Memorith.Api.Events;

/// <summary>
/// Resolves and validates a guest reference (<c>guestRefKind</c> + <c>guestRef</c>) for the tenant's identity
/// providers (ADR-0019), on every endpoint that takes one. The result is the reference's stored form: a hashed
/// provider's reference (an email) is hashed here, so the plain value never reaches the database.
/// </summary>
internal static class GuestReference
{
    public const int MaxLength = 512;

    public const string KindDescription =
        "The kind of guestRef: browser_id (default), cdp_guest_ref, or one of the tenant's identity providers (for example email or membershipId).";

    /// <summary>
    /// The stored form of the reference, or null with the problems added to <paramref name="errors"/> under
    /// <paramref name="kindField"/> and <paramref name="refField"/>.
    /// </summary>
    public static (IdentityKind Kind, string Value)? Resolve(
        IdentityProviderSet providers,
        string? kindName,
        string? guestRef,
        Dictionary<string, string[]> errors,
        string kindField = "guestRefKind",
        string refField = "guestRef")
    {
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(errors);
        var known = providers.TryResolveGuestRefKind(kindName, out var kind, out var provider);
        if (!known)
        {
            errors[kindField] = [$"Unknown kind; expected {string.Join(", ", providers.GuestRefKindNames)}."];
        }

        if (string.IsNullOrWhiteSpace(guestRef))
        {
            errors[refField] = ["Required."];
            return null;
        }

        if (guestRef.Length > MaxLength)
        {
            errors[refField] = [$"At most {MaxLength} characters."];
            return null;
        }

        var hashed = provider is { Hash: IdentityHash.Sha256 };
        if (!hashed && ContainsEmail(guestRef))
        {
            errors[refField] = ["Must not be an email address (only a hashed identity provider such as email may be one)."];
            return null;
        }

        return known ? (kind, provider?.StoredValue(guestRef) ?? guestRef.Trim()) : null;
    }

    /// <summary>Whether <paramref name="value"/> contains an email address.</summary>
    public static bool ContainsEmail(string value) =>
        !string.Equals(EmailScrubber.RedactText(value), value, StringComparison.Ordinal);
}
