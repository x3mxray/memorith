using System.Text.Json;
using Memorith.Core.Messages;
using Memorith.Infrastructure.Persistence;

namespace Memorith.Infrastructure.Profiles;

// Wolverine handlers of the Recommendation role's profile update, registered by AddMemorithGuestProfiles in
// Memorith.Workers only. They take MemorithDbContext as a parameter, so Wolverine wraps each in one transaction on
// that context (AutoApplyTransactions). Messages are partitioned by guest id, so a guest's profile is never built
// concurrently. Not named "*Handler" (see IngestionHandlers.cs).

/// <summary>Handles <see cref="MemoryChanged"/> (Recommendation role): rebuilds the guest's <c>guest_profile</c>.</summary>
public static class MemoryChangedProfileUpdate
{
    public static Task HandleAsync(MemoryChanged message, MemorithDbContext db, GuestProfileBuilder builder, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(builder);
        var trigger = JsonNamingPolicy.SnakeCaseLower.ConvertName(message.Source.ToString());
        return builder.BuildAsync(message.TenantId, message.GuestId, trigger, db, cancellationToken);
    }
}

/// <summary>Handles <see cref="GuestProfileRefreshDue"/> (Recommendation role): retries a deferred profile embedding.</summary>
public static class GuestProfileRefreshDueProfileUpdate
{
    public static Task HandleAsync(GuestProfileRefreshDue message, MemorithDbContext db, GuestProfileBuilder builder, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(builder);
        return builder.BuildAsync(message.TenantId, message.GuestId, "refresh", db, cancellationToken);
    }
}
