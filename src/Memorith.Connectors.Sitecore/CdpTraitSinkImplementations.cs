using Memorith.Core.Cdp;

namespace Memorith.Connectors.Sitecore;

/// <summary>
/// The <c>event</c> trait sink (ADR-0018): one <see cref="CdpTraitEvents.EventType"/> custom event with the full
/// snapshot, through the Edge proxy, for the guest's latest browser id. Keys removed since the last sync are sent once
/// as empty strings, so a condition that reads the latest event never sees a stale value. Works with the CDP embedded
/// in SitecoreAI and needs no credentials (<c>Cdp:Events</c>).
/// </summary>
public sealed class CdpEventTraitSink(ICdpClient cdp) : ICdpTraitSink
{
    public string Name => CdpTraitSinks.Event;

    public async Task<CdpSinkOutcome> WriteAsync(CdpTraitWrite write, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (string.IsNullOrWhiteSpace(write.Target.BrowserId))
        {
            return CdpSinkOutcome.NoTarget;
        }

        var ext = new Dictionary<string, object>(write.Traits, StringComparer.Ordinal);
        foreach (var key in write.RemovedKeys)
        {
            ext.TryAdd(key, string.Empty);
        }

        if (ext.Count == 0)
        {
            return CdpSinkOutcome.Written;
        }

        if (ext.Count > CdpTraitEvents.MaxAttributes)
        {
            throw new InvalidOperationException(
                $"A {CdpTraitEvents.EventType} event holds at most {CdpTraitEvents.MaxAttributes} attributes; this snapshot has {ext.Count} (removed keys included). Shorten the pack's trait map.");
        }

        await cdp.SendEventAsync(new CdpEvent(write.Target.BrowserId, CdpTraitEvents.EventType, ext), cancellationToken).ConfigureAwait(false);
        return CdpSinkOutcome.Written;
    }
}

/// <summary>
/// The <c>dataExtension</c> trait sink (standalone Sitecore CDP only): upserts the snapshot into the guest's data
/// extension (<c>Cdp:DataExtension</c>) through the Guest REST API and deletes the removed keys. Addressed by the guest's
/// <c>cdp_guest_ref</c> identity; a guest CDP doesn't know yet (an anonymous guest not yet visible on the REST API) is
/// "retry later".
/// </summary>
public sealed class CdpDataExtensionTraitSink(ICdpClient cdp) : ICdpTraitSink
{
    public string Name => CdpTraitSinks.DataExtension;

    public async Task<CdpSinkOutcome> WriteAsync(CdpTraitWrite write, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(write);
        var guestRef = write.Target.CdpGuestRef;
        if (string.IsNullOrWhiteSpace(guestRef))
        {
            return CdpSinkOutcome.NoTarget;
        }

        if (write.Traits.Count > 0)
        {
            var outcome = await cdp.UpsertDataExtensionAsync(guestRef, write.Traits, cancellationToken).ConfigureAwait(false);
            if (outcome == CdpExtensionWrite.GuestNotFound)
            {
                return CdpSinkOutcome.RetryLater;
            }
        }

        if (write.RemovedKeys.Count > 0)
        {
            await cdp.DeleteDataExtensionKeysAsync(guestRef, write.RemovedKeys, cancellationToken).ConfigureAwait(false);
        }

        return CdpSinkOutcome.Written;
    }
}
