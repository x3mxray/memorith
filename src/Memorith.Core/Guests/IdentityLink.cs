using System.Security.Cryptography;
using System.Text;
using Memorith.Core.Tenancy;

namespace Memorith.Core.Guests;

/// <summary>Maps an external identifier to a guest; used for identity resolution and merges.</summary>
/// <remarks>
/// <see cref="Kind"/> is a built-in kind (<see cref="IdentityKind.BrowserId"/>, <see cref="IdentityKind.CdpGuestRef"/>)
/// or the name of one of the tenant's configured identity providers (ADR-0019). A hashed provider's
/// <see cref="Value"/> is already the hash: the plain value is never stored.
/// </remarks>
public sealed class IdentityLink : ITenantOwned
{
    public IdentityLink(Guid id, Guid tenantId, Guid guestId, IdentityKind kind, string value, DateTimeOffset createdAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        Id = id;
        TenantId = tenantId;
        GuestId = guestId;
        Kind = kind;
        Value = value;
        CreatedAt = createdAt;
    }

    public Guid Id { get; private set; }

    public Guid TenantId { get; private set; }

    public Guid GuestId { get; private set; }

    public IdentityKind Kind { get; private set; }

    public string Value { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>Moves the link to another guest (identity merge).</summary>
    public void RelinkTo(Guid guestId) => GuestId = guestId;
}

/// <summary>
/// SHA-256 hashing for identities that must not be stored in plain text (emails, and any identity provider with
/// <see cref="IdentityHash.Sha256"/>): trimmed, lower-cased, lower-case hex output.
/// </summary>
public static class EmailHash
{
    public static string Compute(string email)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);
        var normalized = email.Trim().ToLowerInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexStringLower(hash);
    }

    public static bool IsHash(string value) =>
        value.Length == 64 && value.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));
}
