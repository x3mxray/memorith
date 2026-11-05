using System.Security.Cryptography;
using System.Text;

namespace Memorith.Core.Access;

/// <summary>
/// API key format and hashing. A key is <c>mk_</c> followed by 32 random bytes in base64url (256 bits of
/// entropy). Only its SHA-256 is stored. A slow password hash (bcrypt, Argon2) protects low-entropy secrets
/// against guessing; for a 256-bit random key brute force is already infeasible, so a single SHA-256 is
/// enough and keeps the per-request lookup cheap (an indexed equality match on the hash).
/// </summary>
public static class ApiKeys
{
    public const string Prefix = "mk_";

    /// <summary>Length of the stored hash in bytes (SHA-256).</summary>
    public const int HashLength = 32;

    /// <summary>Length of <see cref="ApiClient.KeyPrefix"/>: <c>mk_</c> plus a few key characters.</summary>
    public const int DisplayPrefixLength = 10;

    private const int SecretBytes = 32;

    /// <summary>A new random key. Show it to the caller once; store only <see cref="Hash"/>.</summary>
    public static string Generate() =>
        Prefix + Convert.ToBase64String(RandomNumberGenerator.GetBytes(SecretBytes))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] Hash(string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        return SHA256.HashData(Encoding.UTF8.GetBytes(key));
    }

    /// <summary>The non-secret start of a key, for display.</summary>
    public static string DisplayPrefix(string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        return key.Length <= DisplayPrefixLength ? key : key[..DisplayPrefixLength];
    }

    /// <summary>Cheap shape check before any database lookup.</summary>
    public static bool LooksLikeKey(string? key) =>
        key is { Length: > 20 and < 200 } && key.StartsWith(Prefix, StringComparison.Ordinal);
}
