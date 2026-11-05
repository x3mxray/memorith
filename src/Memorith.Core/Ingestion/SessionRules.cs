namespace Memorith.Core.Ingestion;

/// <summary>Session boundaries, by inactivity gap (architecture §4.4). Pure: every time is passed in.</summary>
public static class SessionRules
{
    /// <summary>
    /// Whether a signal at <paramref name="occurredAt"/> starts a new session for a guest whose last activity
    /// was <paramref name="lastActivityAt"/> (<see langword="null"/>: the guest has never been seen).
    /// </summary>
    /// <remarks>
    /// A new session starts on the guest's first signal, after more than <paramref name="inactivityGap"/>
    /// without activity, or when the caller's session id changes. A late signal (older than the last activity)
    /// never starts a session: it belongs to a session that has already been seen.
    /// </remarks>
    /// <param name="lastActivityAt">Time of the guest's latest signal so far.</param>
    /// <param name="currentExternalSessionId">The caller's session id of the current session, if it sent one.</param>
    /// <param name="occurredAt">Time of the new signal.</param>
    /// <param name="externalSessionId">The caller's session id on the new signal, if any.</param>
    /// <param name="inactivityGap">How long a guest may be inactive before the next signal opens a new session.</param>
    public static bool StartsNewSession(
        DateTimeOffset? lastActivityAt,
        string? currentExternalSessionId,
        DateTimeOffset occurredAt,
        string? externalSessionId,
        TimeSpan inactivityGap)
    {
        if (inactivityGap <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(inactivityGap), inactivityGap, "The inactivity gap must be positive.");
        }

        if (lastActivityAt is not { } last)
        {
            return true;
        }

        if (occurredAt < last)
        {
            return false;
        }

        if (occurredAt - last > inactivityGap)
        {
            return true;
        }

        return !string.IsNullOrEmpty(externalSessionId)
            && !string.IsNullOrEmpty(currentExternalSessionId)
            && !string.Equals(externalSessionId, currentExternalSessionId, StringComparison.Ordinal);
    }

    /// <summary>Whether a session whose last activity was <paramref name="lastActivityAt"/> has ended by <paramref name="now"/>.</summary>
    public static bool HasEnded(DateTimeOffset lastActivityAt, DateTimeOffset now, TimeSpan inactivityGap) =>
        now - lastActivityAt > inactivityGap;
}
