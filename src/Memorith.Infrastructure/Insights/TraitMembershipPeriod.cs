using Memorith.Core.Insights;
using Memorith.Core.Tenancy;

namespace Memorith.Infrastructure.Insights;

/// <summary>
/// One <c>trait_membership</c> row (architecture §4.5, T4d.9): the guest belonged to the segment
/// <see cref="Trait"/> = <see cref="Value"/> from <see cref="ValidFrom"/> until <see cref="ValidTo"/> (open while null).
/// The Insights API counts guests per segment at any point in time from these intervals; it never returns a guest id.
/// A guest has at most one open row per segment.
/// </summary>
public sealed class TraitMembershipPeriod : ITenantOwned
{
    public TraitMembershipPeriod(Guid id, Guid tenantId, Guid guestId, string trait, string value, DateTimeOffset validFrom)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(trait);
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (trait.Length > TraitSegments.MaxTraitLength || value.Length > TraitSegments.MaxValueLength)
        {
            throw new ArgumentException($"A trait is at most {TraitSegments.MaxTraitLength} characters and a value at most {TraitSegments.MaxValueLength}.");
        }

        Id = id;
        TenantId = tenantId;
        GuestId = guestId;
        Trait = trait;
        Value = value;
        ValidFrom = validFrom;
    }

    public Guid Id { get; private set; }

    public Guid TenantId { get; private set; }

    public Guid GuestId { get; private set; }

    /// <summary>The pack's trait key without prefix, e.g. <c>travelParty</c>.</summary>
    public string Trait { get; private set; }

    /// <summary>The value, lower-case (<see cref="TraitSegments.Normalize"/>).</summary>
    public string Value { get; private set; }

    public DateTimeOffset ValidFrom { get; private set; }

    /// <summary>When the guest left the segment; null while they are in it.</summary>
    public DateTimeOffset? ValidTo { get; private set; }

    public bool IsOpen => ValidTo is null;

    /// <summary>Ends the membership at <paramref name="at"/> (never before it began).</summary>
    public void Close(DateTimeOffset at) => ValidTo ??= at < ValidFrom ? ValidFrom : at;
}
