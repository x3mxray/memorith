using Memorith.Core.Guests;
using Memorith.Core.Insights;
using Memorith.Core.Tenancy;
using Memorith.Infrastructure.Insights;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Memorith.Infrastructure.Persistence.Configurations;

/// <summary><c>trait_membership</c>: a guest's segment memberships over time (architecture §4.5, T4d.9).</summary>
internal sealed class TraitMembershipPeriodConfiguration : IEntityTypeConfiguration<TraitMembershipPeriod>
{
    public void Configure(EntityTypeBuilder<TraitMembershipPeriod> builder)
    {
        builder.ToTable("trait_membership");
        builder.HasKey(m => m.Id);
        builder.Property(m => m.Id).ValueGeneratedNever();
        builder.Property(m => m.Trait).HasMaxLength(TraitSegments.MaxTraitLength);
        builder.Property(m => m.Value).HasMaxLength(TraitSegments.MaxValueLength);
        builder.Ignore(m => m.IsOpen);

        builder.HasOne<Tenant>().WithMany().HasForeignKey(m => m.TenantId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Guest>().WithMany().HasForeignKey(m => m.GuestId).OnDelete(DeleteBehavior.Cascade);

        // The Insights API's counts: a tenant's segments of one trait, by start.
        builder.HasIndex(m => new { m.TenantId, m.Trait, m.Value, m.ValidFrom });

        // The recorder's read: a guest's open memberships; and one open row per segment and guest.
        builder.HasIndex(m => new { m.GuestId, m.Trait, m.Value }).IsUnique().HasFilter("valid_to IS NULL");
    }
}
