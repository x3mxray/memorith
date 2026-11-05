using System.Security.Cryptography;
using System.Text;
using Memorith.Core.Tenancy;

namespace Memorith.Core.Guests;

/// <summary>The kind of external identifier an <see cref="IdentityLink"/> carries.</summary>
public enum IdentityKind
{
    CdpGuestRef,
    BrowserId,
    OrdercloudUser,

    /// <summary>Lower-case hex SHA-256 of the normalized email. Plain emails are never stored.</summary>
    EmailSha256,
}

/// <summary>Maps an external identifier to a guest; used for identity resolution and merges.</summary>
public sealed class IdentityLink : ITenantOwned
{
    public IdentityLink(Guid id, Guid tenantId, Guid guestId, IdentityKind kind, string value, DateTimeOffset createdAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (kind == IdentityKind.EmailSha256 && !EmailHash.IsHash(value))
        {
            throw new ArgumentException("Email identities must be stored as a SHA-256 hash; use IdentityLink.ForEmail.", nameof(value));
        }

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

    /// <summary>Creates an email identity link, hashing the email so it is never stored in plain text.</summary>
    public static IdentityLink ForEmail(Guid id, Guid tenantId, Guid guestId, string email, DateTimeOffset createdAt) =>
        new(id, tenantId, guestId, IdentityKind.EmailSha256, EmailHash.Compute(email), createdAt);

    /// <summary>Moves the link to another guest (identity merge).</summary>
    public void RelinkTo(Guid guestId) => GuestId = guestId;
}

/// <summary>SHA-256 hashing for email identities: trimmed, lower-cased, lower-case hex output.</summary>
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
