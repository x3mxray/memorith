namespace Memorith.Core.Cdp;

/// <summary>An identifier of a CDP guest (<c>identifiers.provider</c> + <c>identifiers.id</c>).</summary>
public sealed record CdpIdentifier(string Provider, string Id);

/// <summary>A CDP guest, as far as Memorith needs it.</summary>
/// <param name="Ref">The guest reference, the id in <c>/v2.1/guests/{guestRef}</c>.</param>
/// <param name="GuestType">CDP's guest type (<c>visitor</c>, <c>customer</c>, ...), if returned.</param>
/// <param name="Identifiers">The guest's identifiers.</param>
public sealed record CdpGuest(string Ref, string? GuestType, IReadOnlyList<CdpIdentifier> Identifiers);

/// <summary>What an upsert of the guest's data extension did.</summary>
public enum CdpExtensionWrite
{
    /// <summary>The extension existed; the given keys were set (PATCH), other keys kept.</summary>
    Updated,

    /// <summary>The guest had no such extension; it was created with the given keys.</summary>
    Created,

    /// <summary>CDP has no guest with this reference. Nothing was written.</summary>
    GuestNotFound,
}

/// <summary>
/// A custom event for one browser, sent through the Sitecore Edge proxy (architecture §6.2): no CDP credentials are
/// needed, and it lands on the guest of <see cref="BrowserId"/>.
/// </summary>
/// <param name="BrowserId">The Cloud SDK browser id (Memorith's <c>browser_id</c> identity).</param>
/// <param name="Type">The event type, upper case (e.g. <c>MEMORY_FACT_LEARNED</c>).</param>
/// <param name="Ext">Flat extension data: string, boolean or number values only.</param>
/// <param name="Page">The page the event refers to, if any.</param>
public sealed record CdpEvent(string BrowserId, string Type, IReadOnlyDictionary<string, object> Ext, string? Page = null);

/// <summary>
/// Sitecore CDP for Memorith (T4.1): guest lookup, the guest's data extension through the Guest REST API v2.1, and
/// custom events. The implementation lives in <c>Memorith.Connectors.Sitecore</c>; tests fake this interface.
/// Values in a data extension are flat: string, boolean, integer or floating-point. Keys must pass
/// <see cref="CdpKeys.IsValid"/>.
/// </summary>
public interface ICdpClient
{
    /// <summary>The guest with reference <paramref name="guestRef"/>, or null when CDP has none.</summary>
    Task<CdpGuest?> GetGuestAsync(string guestRef, CancellationToken cancellationToken = default);

    /// <summary>The reference of the guest with <paramref name="identifier"/> (exact match), or null.</summary>
    Task<string?> FindGuestRefAsync(CdpIdentifier identifier, CancellationToken cancellationToken = default);

    /// <summary>
    /// The key-value pairs of the configured data extension of the guest, without CDP's own fields
    /// (<c>name</c>, <c>key</c>, <c>ref</c>, <c>href</c>, timestamps); null when the guest or the extension doesn't exist.
    /// </summary>
    Task<IReadOnlyDictionary<string, object>?> GetDataExtensionAsync(string guestRef, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets <paramref name="values"/> in the configured data extension of the guest, leaving its other keys alone
    /// (PATCH); creates the extension when the guest has none.
    /// </summary>
    Task<CdpExtensionWrite> UpsertDataExtensionAsync(string guestRef, IReadOnlyDictionary<string, object> values, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes <paramref name="keys"/> from the configured data extension of the guest. Returns false when the guest
    /// or the extension doesn't exist (nothing to remove).
    /// </summary>
    Task<bool> DeleteDataExtensionKeysAsync(string guestRef, IReadOnlyCollection<string> keys, CancellationToken cancellationToken = default);

    /// <summary>Sends a custom event; returns CDP's event reference.</summary>
    Task<string?> SendEventAsync(CdpEvent cdpEvent, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs the SitecoreAI headless personalization <paramref name="friendlyId"/> for <paramref name="browserId"/>
    /// through Edge <c>callFlows</c> (no CDP credentials, only the context ID and site) and returns the JSON its API
    /// response template built, as text; null when the site has no Live personalization with that friendly id (404).
    /// A check for people (<c>cdp-check --read</c>, ADR-0018): the CDP sync never reads CDP.
    /// </summary>
    Task<string?> RunPersonalizationAsync(string browserId, string friendlyId, CancellationToken cancellationToken = default);
}

/// <summary>
/// CDP's rules for data-extension keys and values (Guest REST API v2.1, checked 2026-12-03): keys are alphanumeric
/// camelCase (<c>[a-z][A-Za-z0-9]*</c>, so no <c>_</c> or <c>-</c>), at most <see cref="MaxKeysPerExtension"/> per
/// extension, unique across the guest's extensions; values are string, boolean, integer or floating-point.
/// </summary>
public static class CdpKeys
{
    /// <summary>Most key-value pairs in one data extension.</summary>
    public const int MaxKeysPerExtension = 100;

    /// <summary>The data extension names CDP allows (at most six per guest).</summary>
    public static IReadOnlyList<string> ExtensionNames { get; } = ["ext", "ext1", "ext2", "ext3", "ext4", "ext5"];

    /// <summary>CDP's own fields in an extension object, which can't be used as keys.</summary>
    public static IReadOnlyList<string> Reserved { get; } = ["name", "key", "ref", "href", "createdAt", "modifiedAt", "guest"];

    /// <summary>Whether <paramref name="key"/> is a valid, non-reserved camelCase key.</summary>
    public static bool IsValid(string? key)
    {
        if (string.IsNullOrEmpty(key) || key[0] is < 'a' or > 'z' || Reserved.Contains(key, StringComparer.Ordinal))
        {
            return false;
        }

        foreach (var c in key)
        {
            if (!char.IsAsciiLetterOrDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Whether <paramref name="value"/> is a type CDP stores in a data extension.</summary>
    public static bool IsValidValue(object? value) => value switch
    {
        string or bool or int or long or short or byte or decimal => true,
        double d => double.IsFinite(d),
        float f => float.IsFinite(f),
        _ => false,
    };

    /// <summary>
    /// The key for a trait: <paramref name="prefix"/> followed by <paramref name="name"/> with its first letter upper
    /// case (<c>memory</c> + <c>travelParty</c> → <c>memoryTravelParty</c>).
    /// </summary>
    public static string Compose(string prefix, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (string.IsNullOrEmpty(prefix))
        {
            return name;
        }

        return string.Concat(prefix, char.ToUpperInvariant(name[0]).ToString(), name.AsSpan(1));
    }
}
