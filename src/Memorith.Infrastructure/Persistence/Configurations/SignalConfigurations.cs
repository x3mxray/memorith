using Memorith.Core.Guests;
using Memorith.Core.Signals;
using Memorith.Core.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Memorith.Infrastructure.Persistence.Configurations;

/// <summary>
/// The model for <c>signal</c>. The table itself is created by raw SQL in the <c>InitialCreate</c>
/// migration because EF cannot express <c>PARTITION BY RANGE (occurred_at)</c>; this configuration must
/// stay in step with that SQL. Later schema changes to <c>signal</c> can use normal EF migrations
/// (Postgres propagates <c>ALTER TABLE</c> and <c>CREATE INDEX</c> on the parent to every partition).
/// </summary>
internal sealed class SignalConfiguration : IEntityTypeConfiguration<Signal>
{
    public void Configure(EntityTypeBuilder<Signal> builder)
    {
        builder.ToTable("signal");

        // A primary key on a partitioned table must include the partition key.
        builder.HasKey(s => new { s.Id, s.OccurredAt });
        builder.Property(s => s.Id).ValueGeneratedNever();
        builder.Property(s => s.Kind).HasConversion(new SnakeCaseEnumConverter<SignalKind>()).HasMaxLength(32);
        builder.Property(s => s.EventId).HasMaxLength(256);
        builder.Property(s => s.Source).HasMaxLength(64);
        builder.Property(s => s.Payload).HasColumnType("jsonb");
        builder.Property(s => s.ExtractionState).HasConversion(new SnakeCaseEnumConverter<ExtractionState>()).HasMaxLength(32);

        builder.HasOne<Tenant>().WithMany().HasForeignKey(s => s.TenantId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Guest>().WithMany().HasForeignKey(s => s.GuestId).OnDelete(DeleteBehavior.Cascade);

        // Uniqueness of (tenant_id, event_id) lives in signal_dedupe; see SignalDedupeEntry.
        builder.HasIndex(s => new { s.TenantId, s.GuestId, s.OccurredAt });
        builder.HasIndex(s => s.GuestId);
    }
}

internal sealed class SignalDedupeConfiguration : IEntityTypeConfiguration<SignalDedupeEntry>
{
    public void Configure(EntityTypeBuilder<SignalDedupeEntry> builder)
    {
        builder.ToTable("signal_dedupe");
        builder.HasKey(d => new { d.TenantId, d.EventId });
        builder.Property(d => d.EventId).HasMaxLength(256);
        builder.Property(d => d.CreatedAt).HasDefaultValueSql("now()");

        builder.HasOne<Tenant>().WithMany().HasForeignKey(d => d.TenantId).OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(d => d.OccurredAt);
    }
}
