using Memorith.Core.Tenancy;

namespace Memorith.Infrastructure.Cdp;

/// <summary>Where a guest's CDP sync stands.</summary>
public enum CdpSyncStatus
{
    /// <summary>CDP has <see cref="CdpSyncState.Traits"/> (or the guest had nothing to sync yet).</summary>
    Synced,

    /// <summary>The last attempt failed or CDP didn't know the guest yet; the retry timer tries again at <see cref="CdpSyncState.RetryAt"/>.</summary>
    Failed,

    /// <summary>No sink could address the guest (no browser id, no guest ref); the next memory change tries again.</summary>
    NoTarget,
}

/// <summary>
/// One <c>cdp_sync_state</c> row (architecture §4.5, §6.2): the traits last written to CDP for a guest, so the CDP Sync
/// Worker calls CDP only when they change and can name the keys that were removed. <see cref="Traits"/> and
/// <see cref="TraitsHash"/> always describe what CDP has; a failed attempt changes only the retry columns.
/// </summary>
public sealed class CdpSyncState : ITenantOwned
{
    public CdpSyncState(Guid tenantId, Guid guestId, DateTimeOffset createdAt)
    {
        TenantId = tenantId;
        GuestId = guestId;
        CreatedAt = createdAt;
        UpdatedAt = createdAt;
    }

    public Guid TenantId { get; private set; }

    public Guid GuestId { get; private set; }

    /// <summary>The hash of the last synced snapshot and its sinks (<c>CdpTraitSnapshot.Hash</c>); null before the first sync.</summary>
    public string? TraitsHash { get; private set; }

    /// <summary>The last synced snapshot as a JSON object (<c>jsonb</c>), CDP key → value.</summary>
    public string Traits { get; private set; } = "{}";

    /// <summary>The sinks the last snapshot went to, comma-separated.</summary>
    public string Sinks { get; private set; } = string.Empty;

    public CdpSyncStatus Status { get; private set; } = CdpSyncStatus.Synced;

    public DateTimeOffset? SyncedAt { get; private set; }

    /// <summary>When the retry timer publishes <c>CdpSyncDue</c>; null when no retry is pending.</summary>
    public DateTimeOffset? RetryAt { get; private set; }

    /// <summary>Failed attempts since the last success (drives the backoff).</summary>
    public int Attempts { get; private set; }

    /// <summary>The last failure, cut to 500 characters, for operators. Never contains trait values.</summary>
    public string? LastError { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public void MarkSynced(string traitsJson, string traitsHash, string sinks, DateTimeOffset at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(traitsJson);
        ArgumentException.ThrowIfNullOrWhiteSpace(traitsHash);
        Traits = traitsJson;
        TraitsHash = traitsHash;
        Sinks = sinks;
        Status = CdpSyncStatus.Synced;
        SyncedAt = at;
        RetryAt = null;
        Attempts = 0;
        LastError = null;
        UpdatedAt = at;
    }

    public void MarkFailed(string error, DateTimeOffset retryAt, DateTimeOffset at)
    {
        Status = CdpSyncStatus.Failed;
        RetryAt = retryAt;
        Attempts++;
        LastError = error.Length <= 500 ? error : error[..500];
        UpdatedAt = at;
    }

    public void MarkNoTarget(DateTimeOffset at)
    {
        Status = CdpSyncStatus.NoTarget;
        RetryAt = null;
        UpdatedAt = at;
    }

    /// <summary>Re-arms a due retry (the timer, so another pod doesn't publish it again).</summary>
    public void Rearm(DateTimeOffset retryAt) => RetryAt = retryAt;
}
