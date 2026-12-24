using System.Text.Json;
using Memorith.Core.Messages;
using Memorith.Infrastructure.Persistence;

namespace Memorith.Infrastructure.Insights;

// The Insights recorder's Wolverine handler, registered by AddMemorithInsightsRecorder in Memorith.Workers only. It takes
// MemorithDbContext as a parameter, so Wolverine wraps it in one transaction on that context; MemoryChanged also has the
// profile update's and the CDP sync's handlers, and all of them run in one chain. Not named "*Handler" (see
// IngestionHandlers.cs).

/// <summary>Handles <see cref="MemoryChanged"/>: updates the guest's segment memberships (<c>trait_membership</c>).</summary>
public static class MemoryChangedInsights
{
    public static Task HandleAsync(MemoryChanged message, MemorithDbContext db, TraitMembershipRecorder recorder, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(recorder);
        var trigger = JsonNamingPolicy.SnakeCaseLower.ConvertName(message.Source.ToString());
        return recorder.RecordAsync(message.TenantId, message.GuestId, trigger, db, cancellationToken);
    }
}
