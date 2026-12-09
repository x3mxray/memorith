namespace Memorith.Core.Cdp;

/// <summary>The trait sink names <c>Cdp:Sinks</c> accepts (architecture §6.2, ADR-0018).</summary>
public static class CdpTraitSinks
{
    /// <summary>One <see cref="CdpTraitEvents.EventType"/> custom event per change, through the Edge proxy (any CDP, including the one embedded in SitecoreAI).</summary>
    public const string Event = "event";

    /// <summary>The guest's data extension through the Guest REST API (standalone Sitecore CDP only).</summary>
    public const string DataExtension = "dataExtension";

    /// <summary>Every sink name this release implements.</summary>
    public static IReadOnlyList<string> Known { get; } = [Event, DataExtension];
}

/// <summary>The custom event that carries a trait snapshot (ADR-0018).</summary>
public static class CdpTraitEvents
{
    /// <summary>The event type. A Page builder custom condition reads the latest one from <c>profile.sessions</c>.</summary>
    public const string EventType = "MEMORITH_TRAITS";

    /// <summary>Most attributes CDP keeps in a custom event's <c>ext</c> (SitecoreAI docs, risk #25).</summary>
    public const int MaxAttributes = 50;
}

/// <summary>How the CDP Sync Worker can address the guest in CDP.</summary>
/// <param name="BrowserId">The guest's most recent Cloud SDK browser id, if any (the <c>event</c> sink).</param>
/// <param name="CdpGuestRef">The guest's CDP guest ref, if known (the <c>dataExtension</c> sink).</param>
public sealed record CdpTraitTarget(string? BrowserId, string? CdpGuestRef);

/// <summary>One change of a guest's traits, for a sink to write.</summary>
/// <param name="TenantId">The guest's tenant.</param>
/// <param name="GuestId">Memorith's guest id (never sent to CDP).</param>
/// <param name="Target">How the guest is addressed in CDP.</param>
/// <param name="Traits">The full snapshot: every mapped trait that has a value, by CDP key.</param>
/// <param name="RemovedKeys">Keys the last synced snapshot had and this one hasn't.</param>
public sealed record CdpTraitWrite(
    Guid TenantId,
    Guid GuestId,
    CdpTraitTarget Target,
    IReadOnlyDictionary<string, object> Traits,
    IReadOnlyCollection<string> RemovedKeys);

/// <summary>What a sink did with a <see cref="CdpTraitWrite"/>.</summary>
public enum CdpSinkOutcome
{
    /// <summary>CDP has the snapshot (or there was nothing to send).</summary>
    Written,

    /// <summary>The guest can't be addressed by this sink (no browser id, no guest ref). Nothing was sent.</summary>
    NoTarget,

    /// <summary>CDP doesn't know the guest yet (an anonymous guest not visible on the REST API): try again later.</summary>
    RetryLater,
}

/// <summary>
/// Writes a guest's <c>memory*</c> traits to CDP in one way (architecture §6.2). Implementations live in
/// <c>Memorith.Connectors.Sitecore</c>; the CDP Sync Worker picks them by <see cref="Name"/> from <c>Cdp:Sinks</c>.
/// A sink may throw on a CDP failure; the worker records it and retries later.
/// </summary>
public interface ICdpTraitSink
{
    /// <summary>The name in <c>Cdp:Sinks</c> (<see cref="CdpTraitSinks"/>).</summary>
    string Name { get; }

    Task<CdpSinkOutcome> WriteAsync(CdpTraitWrite write, CancellationToken cancellationToken = default);
}
