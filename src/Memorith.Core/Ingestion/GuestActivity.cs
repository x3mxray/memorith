using Memorith.Core.Tenancy;

namespace Memorith.Core.Ingestion;

/// <summary>
/// The Ingestion Worker's per-guest state (<c>guest_activity</c>): the current session and whether the guest
/// has ever bought something. One row per guest, written only by the guest's own (ordered) message handlers.
/// </summary>
public sealed class GuestActivity : ITenantOwned
{
    public const int MaxSessionIdLength = 128;

    public GuestActivity(Guid tenantId, Guid guestId)
    {
        TenantId = tenantId;
        GuestId = guestId;
        SessionId = string.Empty;
    }

    public Guid TenantId { get; private set; }

    public Guid GuestId { get; private set; }

    /// <summary>
    /// The current session, as Memorith names it: an id generated when the session starts, never the caller's (that is
    /// <see cref="ExternalSessionId"/>), so <c>SessionStarted</c> carries no site identifier.
    /// </summary>
    public string SessionId { get; private set; }

    /// <summary>The caller's session id for the current session, if it sent one.</summary>
    public string? ExternalSessionId { get; private set; }

    public DateTimeOffset? SessionStartedAt { get; private set; }

    /// <summary>Time of the guest's latest signal (event time).</summary>
    public DateTimeOffset? LastActivityAt { get; private set; }

    /// <summary>Sessions seen so far. A new session when this was already above zero is a return visit.</summary>
    public int SessionCount { get; private set; }

    /// <summary>True once an ORDER signal was seen (<c>OnReturn</c> extracts purchasing guests eagerly).</summary>
    public bool HasOrdered { get; private set; }

    /// <summary>Starts a new session at <paramref name="at"/>.</summary>
    /// <returns>True when the guest had a session before (a return visit).</returns>
    public bool StartSession(string sessionId, string? externalSessionId, DateTimeOffset at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var returning = SessionCount > 0;
        SessionId = Truncate(sessionId)!;
        ExternalSessionId = Truncate(externalSessionId);
        SessionStartedAt = at;
        SessionCount++;
        Touch(at);
        return returning;
    }

    /// <summary>Records activity at <paramref name="at"/>; late signals do not move the last activity back.</summary>
    public void Touch(DateTimeOffset at)
    {
        if (LastActivityAt is not { } last || at > last)
        {
            LastActivityAt = at;
        }
    }

    public void MarkOrdered() => HasOrdered = true;

    /// <summary>
    /// Folds the state of a guest merged into this one: the session with the later activity wins, and a purchase
    /// by either guest carries over.
    /// </summary>
    public void MergeFrom(GuestActivity other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (other.LastActivityAt is { } at && (LastActivityAt is not { } last || at > last))
        {
            SessionId = other.SessionId;
            ExternalSessionId = other.ExternalSessionId;
            SessionStartedAt = other.SessionStartedAt;
            LastActivityAt = at;
        }

        HasOrdered |= other.HasOrdered;
        SessionCount += other.SessionCount;
    }

    private static string? Truncate(string? value) =>
        value is { Length: > MaxSessionIdLength } ? value[..MaxSessionIdLength] : value;
}
