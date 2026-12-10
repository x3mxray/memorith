using Memorith.Core.Messages;
using Memorith.Infrastructure.Persistence;

namespace Memorith.Infrastructure.Erasure;

// The Wolverine handler of GDPR erasure, registered by AddMemorithErasure in Memorith.Workers only. It takes
// MemorithDbContext as a parameter, so Wolverine wraps it in one transaction on that context; the message is partitioned by
// guest id, so it never runs next to another handler of the same guest. Not named "*Handler" (see IngestionHandlers.cs).

/// <summary>Handles <see cref="GuestErased"/> (every Workers process): clears CDP, deletes the guest's data, writes the tombstone.</summary>
public static class GuestErasedErasure
{
    public static Task HandleAsync(GuestErased message, MemorithDbContext db, GuestEraser eraser, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(eraser);
        return eraser.EraseAsync(message, db, cancellationToken);
    }
}
