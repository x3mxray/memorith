namespace Memorith.Core.Guests;

/// <summary>How an identity provider's ids are stored.</summary>
public enum IdentityHash
{
    /// <summary>As sent, trimmed (a membership number, a commerce user id).</summary>
    None,

    /// <summary>Only the SHA-256 of the trimmed, lower-cased id (<see cref="EmailHash.Compute"/>); required for emails.</summary>
    Sha256,
}

/// <summary>
/// One identity provider a tenant accepts (ADR-0019): a site login such as <c>email</c> or <c>membershipId</c>.
/// Configured, never fixed in code.
/// </summary>
/// <param name="Kind">The provider's name, used as <c>identity_link.kind</c> and as <c>guestRefKind</c>.</param>
/// <param name="Hash">How its ids are stored.</param>
/// <param name="DataMember">An event <c>data</c> member that also carries this identity (e.g. <c>ordercloudUserId</c>), or null.</param>
public sealed record IdentityProvider(IdentityKind Kind, IdentityHash Hash, string? DataMember)
{
    /// <summary>The value stored for <paramref name="id"/>: its hash, or the id trimmed.</summary>
    public string StoredValue(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return Hash == IdentityHash.Sha256 ? EmailHash.Compute(id) : id.Trim();
    }
}

/// <summary>The identity providers of one tenant, with the two built-in kinds.</summary>
public sealed class IdentityProviderSet
{
    private readonly Dictionary<string, IdentityProvider> byName;

    public IdentityProviderSet(IEnumerable<IdentityProvider> providers)
    {
        ArgumentNullException.ThrowIfNull(providers);
        Providers = [.. providers.OrderBy(p => p.Kind.Name, StringComparer.Ordinal)];
        if (Providers.FirstOrDefault(p => p.Kind.IsBuiltIn) is { } builtIn)
        {
            throw new ArgumentException($"'{builtIn.Kind}' is built in and can't be configured as an identity provider.", nameof(providers));
        }

        byName = Providers.ToDictionary(p => p.Kind.Name, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>A set without providers: only the built-in kinds.</summary>
    public static IdentityProviderSet Empty { get; } = new([]);

    /// <summary>The configured providers, by name.</summary>
    public IReadOnlyList<IdentityProvider> Providers { get; }

    /// <summary>The names accepted as <c>guestRefKind</c>: the built-in kinds, then the providers.</summary>
    public IEnumerable<string> GuestRefKindNames =>
        new[] { IdentityKind.BrowserId.Name, IdentityKind.CdpGuestRef.Name }.Concat(Providers.Select(p => p.Kind.Name));

    /// <summary>The provider named <paramref name="name"/> (ignoring case); false for a built-in or unknown name.</summary>
    public bool TryGetProvider(string? name, out IdentityProvider provider)
    {
        provider = null!;
        return name is not null && byName.TryGetValue(name.Trim(), out provider!);
    }

    /// <summary>
    /// Resolves a <c>guestRefKind</c>: null or empty is <see cref="IdentityKind.BrowserId"/>; a built-in name or a
    /// provider (ignoring case). <paramref name="provider"/> is set for a provider.
    /// </summary>
    public bool TryResolveGuestRefKind(string? name, out IdentityKind kind, out IdentityProvider? provider)
    {
        provider = null;
        kind = IdentityKind.BrowserId;
        if (string.IsNullOrWhiteSpace(name) || string.Equals(name.Trim(), IdentityKind.BrowserId.Name, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(name.Trim(), IdentityKind.CdpGuestRef.Name, StringComparison.OrdinalIgnoreCase))
        {
            kind = IdentityKind.CdpGuestRef;
            return true;
        }

        if (TryGetProvider(name, out var found))
        {
            provider = found;
            kind = found.Kind;
            return true;
        }

        return false;
    }
}

/// <summary>The identity providers each tenant accepts (ADR-0019; <c>Identity</c> configuration section).</summary>
public interface IIdentityProviders
{
    IdentityProviderSet Get(Guid tenantId);
}
