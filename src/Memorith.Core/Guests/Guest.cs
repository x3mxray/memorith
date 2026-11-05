using Memorith.Core.Tenancy;

namespace Memorith.Core.Guests;

/// <summary>Lifecycle state of a guest record.</summary>
public enum GuestStatus
{
    Active,
    Erasing,
    Erased,
}

/// <summary>
/// A shopper, identified internally. The id is never exposed to Sitecore CDP; external
/// identifiers live in <see cref="IdentityLink"/>.
/// </summary>
public sealed class Guest : ITenantOwned
{
    public Guest(Guid id, Guid tenantId, DateTimeOffset createdAt, bool isSynthetic = false)
    {
        Id = id;
        TenantId = tenantId;
        CreatedAt = createdAt;
        LastSeenAt = createdAt;
        IsSynthetic = isSynthetic;
        Status = GuestStatus.Active;
    }

    public Guid Id { get; private set; }

    public Guid TenantId { get; private set; }

    public GuestStatus Status { get; private set; }

    /// <summary>Set when this (usually anonymous) guest was merged into another guest.</summary>
    public Guid? MergedInto { get; private set; }

    public DateTimeOffset LastSeenAt { get; private set; }

    /// <summary>True for playground personas: excluded from CDP sync, metrics and campaigns.</summary>
    public bool IsSynthetic { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public void MarkSeen(DateTimeOffset at)
    {
        if (at > LastSeenAt)
        {
            LastSeenAt = at;
        }
    }

    public void MergeInto(Guid targetGuestId)
    {
        if (targetGuestId == Id)
        {
            throw new InvalidOperationException("A guest cannot be merged into itself.");
        }

        EnsureActive();
        MergedInto = targetGuestId;
    }

    public void BeginErasure()
    {
        if (Status == GuestStatus.Erased)
        {
            throw new InvalidOperationException($"Guest {Id} is already erased.");
        }

        Status = GuestStatus.Erasing;
    }

    public void CompleteErasure()
    {
        if (Status != GuestStatus.Erasing)
        {
            throw new InvalidOperationException($"Guest {Id} must be in the erasing state to complete erasure.");
        }

        Status = GuestStatus.Erased;
    }

    private void EnsureActive()
    {
        if (Status != GuestStatus.Active)
        {
            throw new InvalidOperationException($"Guest {Id} is {Status}, not active.");
        }
    }
}
