using Memorith.Core.Access;
using Memorith.Core.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Memorith.Infrastructure.Persistence.Configurations;

/// <summary>
/// <c>admin_access_log</c> (architecture §4.5, §10): append-only accountability log of staff access to guest data.
/// The migration adds the trigger that refuses UPDATE, DELETE and TRUNCATE, and grants <c>memorith_admin</c> only INSERT.
/// </summary>
internal sealed class AdminAccessLogConfiguration : IEntityTypeConfiguration<AdminAccessLogEntry>
{
    public void Configure(EntityTypeBuilder<AdminAccessLogEntry> builder)
    {
        builder.ToTable("admin_access_log");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).ValueGeneratedNever();
        builder.Property(e => e.AdminUserId).HasMaxLength(AdminAccessLogEntry.MaxUserIdLength);
        builder.Property(e => e.AdminUserName).HasMaxLength(AdminAccessLogEntry.MaxUserNameLength);
        builder.Property(e => e.Action).HasConversion(new SnakeCaseEnumConverter<AdminAccessAction>()).HasMaxLength(32);
        builder.Property(e => e.Details).HasColumnType("jsonb");

        builder.HasOne<Tenant>().WithMany().HasForeignKey(e => e.TenantId).OnDelete(DeleteBehavior.Restrict);

        // No foreign key to guest: the log must outlive the guest's erasure.
        builder.HasIndex(e => new { e.TenantId, e.GuestId, e.At });
        builder.HasIndex(e => new { e.AdminUserId, e.At });
    }
}
