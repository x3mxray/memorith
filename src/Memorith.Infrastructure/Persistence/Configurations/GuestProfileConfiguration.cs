using Memorith.Core.Guests;
using Memorith.Core.Memory;
using Memorith.Core.Tenancy;
using Memorith.Infrastructure.Profiles;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Memorith.Infrastructure.Persistence.Configurations;

/// <summary>
/// <c>guest_profile</c>: one row per guest, primary key <c>(tenant_id, guest_id)</c>. The embedding is
/// <c>halfvec(512)</c> (architecture §4.5, ADR-0011). Not indexed for vector search: the profile vector is the
/// query, matched against <c>product_embedding</c>.
/// </summary>
internal sealed class GuestProfileConfiguration : IEntityTypeConfiguration<GuestProfileEntry>
{
    public void Configure(EntityTypeBuilder<GuestProfileEntry> builder)
    {
        builder.ToTable("guest_profile");
        builder.HasKey(p => new { p.TenantId, p.GuestId });
        builder.Property(p => p.ProfileEmbedding).HasColumnType($"halfvec({MemoryFact.EmbeddingDimensions})");
        builder.Property(p => p.EmbeddingModel).HasMaxLength(128);
        builder.Property(p => p.ProfileTextHash).HasMaxLength(64);
        builder.Property(p => p.ProfileHash).HasMaxLength(64);
        builder.Property(p => p.Filters).HasColumnType("jsonb");
        builder.Property(p => p.TopAffinities).HasColumnType("jsonb");

        builder.HasOne<Tenant>().WithMany().HasForeignKey(p => p.TenantId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Guest>().WithOne().HasForeignKey<GuestProfileEntry>(p => p.GuestId).OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(p => p.GuestId).IsUnique();

        // The profile embedding timer's scan: deferred embeddings that are due.
        builder.HasIndex(p => p.EmbeddingDueAt).HasFilter("embedding_due_at IS NOT NULL");
    }
}
