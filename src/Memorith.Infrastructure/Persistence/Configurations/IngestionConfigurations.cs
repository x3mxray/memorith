using Memorith.Core.Behaviour;
using Memorith.Core.Guests;
using Memorith.Core.Ingestion;
using Memorith.Core.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Memorith.Infrastructure.Persistence.Configurations;

/// <summary><c>behaviour_aggregate</c>: one decayed score per guest, dimension and key.</summary>
internal sealed class BehaviourAggregateConfiguration : IEntityTypeConfiguration<BehaviourAggregate>
{
    public void Configure(EntityTypeBuilder<BehaviourAggregate> builder)
    {
        builder.ToTable("behaviour_aggregate");
        builder.HasKey(a => new { a.GuestId, a.Dimension, a.Key });
        builder.Property(a => a.Dimension).HasConversion(new SnakeCaseEnumConverter<AffinityDimension>()).HasMaxLength(32);
        builder.Property(a => a.Key).HasMaxLength(BehaviourAggregate.MaxKeyLength);

        builder.HasOne<Tenant>().WithMany().HasForeignKey(a => a.TenantId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Guest>().WithMany().HasForeignKey(a => a.GuestId).OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(a => new { a.TenantId, a.GuestId });
    }
}

/// <summary><c>guest_activity</c>: the Ingestion Worker's session state per guest.</summary>
internal sealed class GuestActivityConfiguration : IEntityTypeConfiguration<GuestActivity>
{
    public void Configure(EntityTypeBuilder<GuestActivity> builder)
    {
        builder.ToTable("guest_activity");
        builder.HasKey(a => a.GuestId);
        builder.Property(a => a.GuestId).ValueGeneratedNever();
        builder.Property(a => a.SessionId).HasMaxLength(GuestActivity.MaxSessionIdLength);
        builder.Property(a => a.ExternalSessionId).HasMaxLength(GuestActivity.MaxSessionIdLength);

        builder.HasOne<Tenant>().WithMany().HasForeignKey(a => a.TenantId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Guest>().WithOne().HasForeignKey<GuestActivity>(a => a.GuestId).OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(a => a.TenantId);
    }
}

/// <summary><c>extraction_batch</c>: per-guest windows of text signals, and the timer's due list.</summary>
internal sealed class ExtractionBatchConfiguration : IEntityTypeConfiguration<ExtractionBatch>
{
    public void Configure(EntityTypeBuilder<ExtractionBatch> builder)
    {
        builder.ToTable("extraction_batch");
        builder.HasKey(b => b.Id);
        builder.Property(b => b.Id).ValueGeneratedNever();
        builder.Property(b => b.Status).HasConversion(new SnakeCaseEnumConverter<ExtractionBatchStatus>()).HasMaxLength(16);
        builder.Property(b => b.CloseReason).HasConversion(new SnakeCaseEnumConverter<BatchCloseReason>()).HasMaxLength(32);
        builder.PrimitiveCollection(b => b.SignalIds)
            .HasField("_signalIds")
            .UsePropertyAccessMode(PropertyAccessMode.Field)
            .HasColumnType("uuid[]");

        builder.HasOne<Tenant>().WithMany().HasForeignKey(b => b.TenantId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Guest>().WithMany().HasForeignKey(b => b.GuestId).OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(b => new { b.TenantId, b.GuestId, b.Status });

        // At most one open batch per guest.
        builder.HasIndex(b => b.GuestId)
            .HasDatabaseName("ix_extraction_batch_open_per_guest")
            .IsUnique()
            .HasFilter("status = 'open'");

        // The batch timer's scan: open batches by due time, across tenants.
        builder.HasIndex(b => b.DueAt)
            .HasDatabaseName("ix_extraction_batch_open_due_at")
            .HasFilter("status = 'open'");
    }
}
