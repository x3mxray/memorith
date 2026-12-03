using Memorith.Core.Guests;
using Memorith.Core.Memory;
using Memorith.Core.Tenancy;
using Memorith.Core.Verticals;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Pgvector;

namespace Memorith.Infrastructure.Persistence.Configurations;

internal sealed class MemoryFactConfiguration : IEntityTypeConfiguration<MemoryFact>
{
    // The domain keeps the embedding as ReadOnlyMemory<float> so Core stays free of Pgvector; the column is vector(512).
    private static readonly ValueConverter<ReadOnlyMemory<float>, Vector> EmbeddingConverter = new(
        value => new Vector(value),
        vector => vector.Memory);

    private static readonly ValueComparer<ReadOnlyMemory<float>> EmbeddingComparer = new(
        (a, b) => EmbeddingEquals(a, b),
        value => value.Length,
        value => new ReadOnlyMemory<float>(value.ToArray()));

    private static bool EmbeddingEquals(ReadOnlyMemory<float> a, ReadOnlyMemory<float> b) => a.Span.SequenceEqual(b.Span);

    public void Configure(EntityTypeBuilder<MemoryFact> builder)
    {
        builder.ToTable("memory_fact");
        builder.HasKey(f => f.Id);
        builder.Property(f => f.Id).ValueGeneratedNever();
        builder.Property(f => f.Type).HasConversion(new SnakeCaseEnumConverter<FactType>()).HasMaxLength(32);
        builder.Property(f => f.Subject).HasMaxLength(128);
        builder.Property(f => f.Predicate).HasMaxLength(64);
        builder.Property(f => f.Value).HasColumnType("jsonb");
        builder.Property(f => f.Text).HasMaxLength(1024);
        builder.Property(f => f.Embedding)
            .HasColumnType($"vector({MemoryFact.EmbeddingDimensions})")
            .HasConversion(EmbeddingConverter, EmbeddingComparer);
        builder.Property(f => f.Source).HasConversion(new SnakeCaseEnumConverter<FactSource>()).HasMaxLength(16);
        builder.Property(f => f.Status).HasConversion(new SnakeCaseEnumConverter<FactStatus>()).HasMaxLength(16);

        // Who the fact is about (ADR-0015): existing rows are about the guest.
        builder.Property(f => f.About).HasConversion(new SnakeCaseEnumConverter<FactAbout>()).HasMaxLength(16).HasDefaultValue(FactAbout.Self);
        builder.Property(f => f.AboutRelation).HasMaxLength(64);

        builder.HasOne<Tenant>().WithMany().HasForeignKey(f => f.TenantId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Guest>().WithMany().HasForeignKey(f => f.GuestId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<MemoryFact>().WithMany().HasForeignKey(f => f.SupersededBy).OnDelete(DeleteBehavior.SetNull);

        // "The guest's active facts": the write cycle, the Memory API and the profile update all start here.
        builder.HasIndex(f => new { f.TenantId, f.GuestId, f.Status });
        builder.HasIndex(f => f.GuestId);

        // The expiry job's scan: only rows that can still expire are indexed.
        builder.HasIndex(f => f.ExpiresAt)
            .HasDatabaseName("ix_memory_fact_expires_at_active")
            .HasFilter("status = 'active' AND expires_at IS NOT NULL");

        // Similar-fact search in the write cycle (cosine distance, `embedding <=> @q`), filtered by guest.
        builder.HasIndex(f => f.Embedding)
            .HasMethod("hnsw")
            .HasOperators("vector_cosine_ops");
    }
}

internal sealed class FactAuditConfiguration : IEntityTypeConfiguration<FactAudit>
{
    public void Configure(EntityTypeBuilder<FactAudit> builder)
    {
        builder.ToTable("fact_audit");
        builder.HasKey(a => a.Id);
        builder.Property(a => a.Id).ValueGeneratedNever();
        builder.Property(a => a.Action).HasConversion(new SnakeCaseEnumConverter<FactAuditAction>()).HasMaxLength(16);
        builder.Property(a => a.Before).HasColumnType("jsonb");
        builder.Property(a => a.After).HasColumnType("jsonb");
        builder.Property(a => a.Actor).HasMaxLength(128);
        builder.PrimitiveCollection(a => a.SignalIds)
            .HasField("_signalIds")
            .UsePropertyAccessMode(PropertyAccessMode.Field)
            .HasColumnType("uuid[]");

        builder.HasOne<Tenant>().WithMany().HasForeignKey(a => a.TenantId).OnDelete(DeleteBehavior.Restrict);

        // Erasing a fact (hard delete) removes its audit payloads with it (diagram 16, "Hard exits").
        builder.HasOne<MemoryFact>().WithMany().HasForeignKey(a => a.FactId).OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(a => new { a.TenantId, a.FactId, a.At });
        builder.HasIndex(a => a.GuestId);
    }
}
