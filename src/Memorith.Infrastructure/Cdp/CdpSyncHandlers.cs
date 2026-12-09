using System.Text.Json;
using Memorith.Core.Messages;
using Memorith.Infrastructure.Persistence;

namespace Memorith.Infrastructure.Cdp;

// Wolverine handlers of the CdpSync role, registered by AddMemorithCdpSync in Memorith.Workers only. They take
// MemorithDbContext as a parameter, so Wolverine wraps each in one transaction on that context. MemoryChanged also has
// the profile update's handler; Wolverine runs both in one chain and one transaction, which is why CdpTraitSync never
// throws on a CDP failure. Not named "*Handler" (see IngestionHandlers.cs).

/// <summary>Handles <see cref="MemoryChanged"/> (CdpSync role): syncs the guest's <c>memory*</c> traits to CDP when they changed.</summary>
public static class MemoryChangedCdpSync
{
    public static Task HandleAsync(MemoryChanged message, MemorithDbContext db, CdpTraitSync sync, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(sync);
        var trigger = JsonNamingPolicy.SnakeCaseLower.ConvertName(message.Source.ToString());
        return sync.SyncAsync(message.TenantId, message.GuestId, trigger, db, cancellationToken);
    }
}

/// <summary>Handles <see cref="CdpSyncDue"/> (CdpSync role): retries a failed sync.</summary>
public static class CdpSyncDueCdpSync
{
    public static Task HandleAsync(CdpSyncDue message, MemorithDbContext db, CdpTraitSync sync, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(sync);
        return sync.SyncAsync(message.TenantId, message.GuestId, "retry", db, cancellationToken);
    }
}
