using Memorith.Core.Tenancy;

namespace Memorith.Core.Guests;

/// <summary>What a consent covers.</summary>
public enum ConsentPurpose
{
    Personalization,
    Profiling,
}

/// <summary>
/// The current consent state of one guest for one purpose (one row per guest and purpose).
/// Checked at intake and before extraction.
/// </summary>
public sealed class Consent : ITenantOwned
{
    public Consent(Guid id, Guid tenantId, Guid guestId, ConsentPurpose purpose, bool granted, string source, DateTimeOffset at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        Id = id;
        TenantId = tenantId;
        GuestId = guestId;
        Purpose = purpose;
        Granted = granted;
        Source = source;
        At = at;
    }

    public Guid Id { get; private set; }

    public Guid TenantId { get; private set; }

    public Guid GuestId { get; private set; }

    public ConsentPurpose Purpose { get; private set; }

    public bool Granted { get; private set; }

    /// <summary>Where the decision came from, e.g. the consent management platform or the API caller.</summary>
    public string Source { get; private set; }

    /// <summary>When the decision was made.</summary>
    public DateTimeOffset At { get; private set; }

    /// <summary>Records a newer decision; older decisions (by <paramref name="at"/>) are ignored.</summary>
    public void Record(bool granted, string source, DateTimeOffset at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        if (at < At)
        {
            return;
        }

        Granted = granted;
        Source = source;
        At = at;
    }
}
