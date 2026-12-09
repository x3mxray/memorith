using Memorith.Core.Guests;
using Memorith.Core.Tenancy;
using Memorith.Infrastructure.Cdp;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Memorith.Infrastructure.Persistence.Configurations;

/// <summary><c>cdp_sync_state</c>: one row per guest that was synced to CDP, primary key <c>(tenant_id, guest_id)</c> (architecture §4.5).</summary>
internal sealed class CdpSyncStateConfiguration : IEntityTypeConfiguration<CdpSyncState>
{
    public void Configure(EntityTypeBuilder<CdpSyncState> builder)
    {
        builder.ToTable("cdp_sync_state");
        builder.HasKey(s => new { s.TenantId, s.GuestId });
        builder.Property(s => s.TraitsHash).HasMaxLength(64);
        builder.Property(s => s.Traits).HasColumnType("jsonb");
        builder.Property(s => s.Sinks).HasMaxLength(200);
        builder.Property(s => s.Status).HasConversion(new SnakeCaseEnumConverter<CdpSyncStatus>()).HasMaxLength(16);
        builder.Property(s => s.LastError).HasMaxLength(500);

        builder.HasOne<Tenant>().WithMany().HasForeignKey(s => s.TenantId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Guest>().WithOne().HasForeignKey<CdpSyncState>(s => s.GuestId).OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(s => s.GuestId).IsUnique();

        // The retry timer's scan: failed syncs that are due.
        builder.HasIndex(s => s.RetryAt).HasFilter("retry_at IS NOT NULL");
    }
}
