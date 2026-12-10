using Memorith.Core.Guests;
using Memorith.Core.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Memorith.Infrastructure.Persistence.Configurations;

/// <summary>
/// <c>erasure_request</c> (architecture §4.5, §13; T5.1): one row per GDPR erasure request. With the guest row it is the
/// tombstone, so it references the guest (restrict: guest rows are never deleted) and holds no PII.
/// </summary>
internal sealed class ErasureRequestConfiguration : IEntityTypeConfiguration<ErasureRequest>
{
    public void Configure(EntityTypeBuilder<ErasureRequest> builder)
    {
        builder.ToTable("erasure_request");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Id).ValueGeneratedNever();
        builder.Property(r => r.Status).HasConversion(new SnakeCaseEnumConverter<ErasureStatus>()).HasMaxLength(16);
        builder.Property(r => r.Cdp).HasConversion(new SnakeCaseEnumConverter<ErasureCdpOutcome>()).HasMaxLength(16);
        builder.Property(r => r.RequestedBy).HasMaxLength(ErasureRequest.MaxRequestedByLength);
        builder.Property(r => r.LastError).HasMaxLength(ErasureRequest.MaxErrorLength);
        builder.Property(r => r.Deleted).HasColumnType("jsonb").HasDefaultValueSql("'{}'::jsonb");

        builder.HasOne<Tenant>().WithMany().HasForeignKey(r => r.TenantId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Guest>().WithMany().HasForeignKey(r => r.GuestId).OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(r => new { r.TenantId, r.GuestId });

        // At most one pending request per guest: a second request returns the first.
        builder.HasIndex(r => r.GuestId).IsUnique().HasFilter("status = 'pending'").HasDatabaseName("ix_erasure_request_guest_id_pending");

        // The erasure timer's scan: pending requests that are due again.
        builder.HasIndex(r => r.RetryAt).HasFilter("retry_at IS NOT NULL");
    }
}
