using Memorith.Core.Tenancy;

namespace Memorith.Core.Guests;

/// <summary>Where a GDPR erasure stands.</summary>
public enum ErasureStatus
{
    /// <summary>The guest is marked <see cref="GuestStatus.Erasing"/>; the Workers have not finished.</summary>
    Pending,

    /// <summary>The guest's data is gone; the guest row and this request are the tombstone.</summary>
    Completed,
}

/// <summary>What the erasure did in Sitecore CDP.</summary>
public enum ErasureCdpOutcome
{
    /// <summary>Not attempted yet (or failed and waiting for a retry).</summary>
    Pending,

    /// <summary>Every sink accepted the clearing write (every <c>memory*</c> key empty or deleted).</summary>
    Cleared,

    /// <summary>Memorith never wrote traits for the guest, so CDP had nothing of ours.</summary>
    NothingSynced,

    /// <summary>No sink could address the guest (no browser id, no CDP guest ref).</summary>
    NoTarget,

    /// <summary>The CdpSync role is off where the erasure ran, or the tenant has no sinks.</summary>
    NotConfigured,

    /// <summary>A synthetic (persona) guest: never synced to CDP.</summary>
    Synthetic,

    /// <summary>
    /// CDP kept failing until <c>Erasure:Cdp:MaxAttempts</c>; Memorith's data was erased anyway and CDP needs an operator.
    /// </summary>
    Failed,
}

/// <summary>
/// One <c>erasure_request</c> row (architecture §13, T5.1): a request to erase a guest, and after completion, with the
/// guest row in status <see cref="GuestStatus.Erased"/>, the tombstone. It holds no PII: ids, who asked (an API client
/// or a staff user), times, row counts per table and the CDP outcome. <see cref="LastError"/> names the sink and the
/// exception type only, never a message (CDP errors can echo a guest ref).
/// </summary>
public sealed class ErasureRequest : ITenantOwned
{
    public const int MaxRequestedByLength = 128;
    public const int MaxErrorLength = 500;

    public ErasureRequest(Guid id, Guid tenantId, Guid guestId, string requestedBy, DateTimeOffset requestedAt, DateTimeOffset redeliverAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestedBy);
        Id = id;
        TenantId = tenantId;
        GuestId = guestId;
        RequestedBy = requestedBy.Length <= MaxRequestedByLength ? requestedBy : requestedBy[..MaxRequestedByLength];
        RequestedAt = requestedAt;
        RetryAt = redeliverAt;
        Status = ErasureStatus.Pending;
        Cdp = ErasureCdpOutcome.Pending;
    }

    // For EF Core materialization.
    private ErasureRequest()
    {
        RequestedBy = string.Empty;
    }

    public Guid Id { get; private set; }

    public Guid TenantId { get; private set; }

    /// <summary>The guest the reference resolved to (after following merges). Internal; never exposed by the API.</summary>
    public Guid GuestId { get; private set; }

    public ErasureStatus Status { get; private set; }

    /// <summary>Who asked: <c>api/{client name}</c> or <c>admin/{staff user}</c>.</summary>
    public string RequestedBy { get; private set; }

    public DateTimeOffset RequestedAt { get; private set; }

    public DateTimeOffset? CompletedAt { get; private set; }

    public ErasureCdpOutcome Cdp { get; private set; }

    /// <summary>
    /// When the erasure timer publishes <c>GuestErased</c> again: after a failed CDP attempt (with backoff), or as a safety
    /// net for a lost message. Null once completed.
    /// </summary>
    public DateTimeOffset? RetryAt { get; private set; }

    /// <summary>Failed CDP attempts.</summary>
    public int Attempts { get; private set; }

    /// <summary>The last CDP failure: sink and exception type, no message.</summary>
    public string? LastError { get; private set; }

    /// <summary>Rows deleted per table (<c>jsonb</c>, table → count), for the record.</summary>
    public string Deleted { get; private set; } = "{}";

    /// <summary>Records a failed CDP attempt; the timer publishes <c>GuestErased</c> again at <paramref name="retryAt"/>.</summary>
    public void CdpFailed(string error, DateTimeOffset retryAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(error);
        EnsurePending();
        Attempts++;
        LastError = error.Length <= MaxErrorLength ? error : error[..MaxErrorLength];
        RetryAt = retryAt;
    }

    /// <summary>Re-arms the safety net (the timer, so another pod doesn't publish the same retry).</summary>
    public void Rearm(DateTimeOffset retryAt)
    {
        if (Status == ErasureStatus.Pending)
        {
            RetryAt = retryAt;
        }
    }

    public void Complete(ErasureCdpOutcome cdp, string deletedJson, DateTimeOffset at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deletedJson);
        EnsurePending();
        if (cdp == ErasureCdpOutcome.Pending)
        {
            throw new ArgumentException("A completed erasure needs a final CDP outcome.", nameof(cdp));
        }

        Status = ErasureStatus.Completed;
        Cdp = cdp;
        Deleted = deletedJson;
        CompletedAt = at;
        RetryAt = null;
    }

    private void EnsurePending()
    {
        if (Status != ErasureStatus.Pending)
        {
            throw new InvalidOperationException($"Erasure {Id} is already {Status}.");
        }
    }
}
