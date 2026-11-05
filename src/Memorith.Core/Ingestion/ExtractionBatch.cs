using Memorith.Core.Tenancy;

namespace Memorith.Core.Ingestion;

/// <summary>How text signals are sent to extraction (architecture §4.4, <c>Extraction:Mode</c>).</summary>
public enum ExtractionMode
{
    /// <summary>Every batch goes to extraction when it closes.</summary>
    Eager,

    /// <summary>
    /// Batches of anonymous, non-purchasing guests are parked when they close and released only when the guest
    /// returns (a later session), identifies (email or OrderCloud user) or buys.
    /// </summary>
    OnReturn,
}

/// <summary>Where an extraction batch is.</summary>
public enum ExtractionBatchStatus
{
    /// <summary>Collecting the guest's text signals.</summary>
    Open,

    /// <summary>Closed, but held back by <see cref="ExtractionMode.OnReturn"/>; its signals are <c>deferred</c>.</summary>
    Parked,

    /// <summary>Closed and handed to extraction (<c>ExtractionBatchReady</c> published).</summary>
    Ready,
}

/// <summary>Why a batch closed.</summary>
public enum BatchCloseReason
{
    /// <summary>The batch reached <c>MaxSignals</c> text signals.</summary>
    MaxSignals,

    /// <summary>The batch was open for <c>MaxAge</c>.</summary>
    MaxAge,

    /// <summary>The guest's session ended (inactivity gap passed, or a new session started).</summary>
    SessionEnd,

    /// <summary>The guest was merged into another guest.</summary>
    Merge,
}

/// <summary>
/// A per-guest window of text signals (<c>extraction_batch</c>). At most one batch per guest is open. It closes
/// at session end, after <c>MaxSignals</c> signals or after <c>MaxAge</c>, whichever comes first; the
/// time-based triggers are found by a timer through <see cref="DueAt"/>.
/// </summary>
public sealed class ExtractionBatch : ITenantOwned
{
    // Not readonly: EF Core materializes the uuid[] column into this field.
    private List<Guid> _signalIds = [];

    public ExtractionBatch(Guid id, Guid tenantId, Guid guestId, DateTimeOffset openedAt)
    {
        Id = id;
        TenantId = tenantId;
        GuestId = guestId;
        Status = ExtractionBatchStatus.Open;
        OpenedAt = openedAt;
        LastActivityAt = openedAt;
        DueAt = openedAt;
    }

    public Guid Id { get; private set; }

    public Guid TenantId { get; private set; }

    public Guid GuestId { get; private set; }

    public ExtractionBatchStatus Status { get; private set; }

    /// <summary>Event time of the first signal in the batch.</summary>
    public DateTimeOffset OpenedAt { get; private set; }

    /// <summary>Event time of the guest's latest signal of any kind while the batch is open (for session end).</summary>
    public DateTimeOffset LastActivityAt { get; private set; }

    /// <summary>
    /// When the timer should next look at this open batch: the earlier of session end
    /// (<see cref="LastActivityAt"/> + gap) and <see cref="OpenedAt"/> + max age.
    /// </summary>
    public DateTimeOffset DueAt { get; private set; }

    public IReadOnlyList<Guid> SignalIds => _signalIds;

    public DateTimeOffset? ClosedAt { get; private set; }

    public BatchCloseReason? CloseReason { get; private set; }

    /// <summary>When a parked batch was released to extraction.</summary>
    public DateTimeOffset? ReleasedAt { get; private set; }

    /// <summary>Adds a text signal; returns false if it is already in the batch.</summary>
    public bool Add(Guid signalId, DateTimeOffset at, BatchWindow window)
    {
        EnsureStatus(ExtractionBatchStatus.Open);
        if (_signalIds.Contains(signalId))
        {
            return false;
        }

        _signalIds.Add(signalId);
        Touch(at, window);
        return true;
    }

    /// <summary>Records the guest's activity (any signal kind) and moves <see cref="DueAt"/>.</summary>
    public void Touch(DateTimeOffset at, BatchWindow window)
    {
        EnsureStatus(ExtractionBatchStatus.Open);
        if (at > LastActivityAt)
        {
            LastActivityAt = at;
        }

        DueAt = window.DueAt(OpenedAt, LastActivityAt);
    }

    /// <summary>Why the batch should close at <paramref name="now"/>, or <see langword="null"/> if it should stay open.</summary>
    public BatchCloseReason? CloseReasonAt(DateTimeOffset now, BatchWindow window)
    {
        if (Status != ExtractionBatchStatus.Open)
        {
            return null;
        }

        if (_signalIds.Count >= window.MaxSignals)
        {
            return BatchCloseReason.MaxSignals;
        }

        if (SessionRules.HasEnded(LastActivityAt, now, window.InactivityGap))
        {
            return BatchCloseReason.SessionEnd;
        }

        return now - OpenedAt >= window.MaxAge ? BatchCloseReason.MaxAge : null;
    }

    /// <summary>Re-arms the timer for an open batch that was looked at but is not due yet.</summary>
    public void Rearm(DateTimeOffset dueAt)
    {
        EnsureStatus(ExtractionBatchStatus.Open);
        DueAt = dueAt;
    }

    /// <summary>
    /// Closes the batch: <see cref="ExtractionBatchStatus.Ready"/> for extraction, or
    /// <see cref="ExtractionBatchStatus.Parked"/> when <paramref name="park"/> (<see cref="ExtractionMode.OnReturn"/>).
    /// </summary>
    public void Close(BatchCloseReason reason, DateTimeOffset at, bool park)
    {
        EnsureStatus(ExtractionBatchStatus.Open);
        Status = park ? ExtractionBatchStatus.Parked : ExtractionBatchStatus.Ready;
        CloseReason = reason;
        ClosedAt = at;
    }

    /// <summary>Hands a parked batch to extraction.</summary>
    public void Release(DateTimeOffset at)
    {
        EnsureStatus(ExtractionBatchStatus.Parked);
        Status = ExtractionBatchStatus.Ready;
        ReleasedAt = at;
    }

    /// <summary>Moves the batch to the guest it was merged into.</summary>
    public void MoveTo(Guid guestId) => GuestId = guestId;

    private void EnsureStatus(ExtractionBatchStatus expected)
    {
        if (Status != expected)
        {
            throw new InvalidOperationException($"Extraction batch {Id} is {Status}, not {expected}.");
        }
    }
}

/// <summary>The batch window settings (<c>Ingestion:Batch</c> and the session inactivity gap).</summary>
/// <param name="MaxSignals">Close after this many text signals.</param>
/// <param name="MaxAge">Close this long after the batch opened.</param>
/// <param name="InactivityGap">Close when the guest's session ends (no activity for this long).</param>
public sealed record BatchWindow(int MaxSignals, TimeSpan MaxAge, TimeSpan InactivityGap)
{
    /// <summary>The earlier of the two time-based triggers. Session end is "more than the gap", so just after it.</summary>
    public DateTimeOffset DueAt(DateTimeOffset openedAt, DateTimeOffset lastActivityAt)
    {
        var maxAge = openedAt + MaxAge;
        var sessionEnd = lastActivityAt + InactivityGap + TimeSpan.FromMilliseconds(1);
        return maxAge <= sessionEnd ? maxAge : sessionEnd;
    }
}
