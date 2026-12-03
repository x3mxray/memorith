using Memorith.Core.Catalog;
using Memorith.Core.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Pgvector;

namespace Memorith.Infrastructure.Persistence.Configurations;

/// <summary>The canonical <c>product</c> table (ADR-0014): typed promoted columns plus <c>attributes jsonb</c>.</summary>
internal sealed class ProductConfiguration : IEntityTypeConfiguration<Product>
{
    public void Configure(EntityTypeBuilder<Product> builder)
    {
        builder.ToTable("product");
        builder.HasKey(p => p.Id);
        builder.Property(p => p.Id).ValueGeneratedNever();
        builder.Property(p => p.Sku).HasMaxLength(CatalogFieldMapper.MaxSkuLength);
        builder.Property(p => p.Source).HasMaxLength(64);
        builder.Property(p => p.Categories).HasColumnType("text[]");
        builder.Property(p => p.Attributes).HasColumnType("jsonb").HasDefaultValueSql("'{}'::jsonb");
        builder.Property(p => p.ContentHash).HasMaxLength(64);
        builder.Property(p => p.Kind).HasMaxLength(CatalogFieldMapper.MaxKindLength);
        builder.Ignore(p => p.IsAvailable);

        builder.HasOne<Tenant>().WithMany().HasForeignKey(p => p.TenantId).OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(p => new { p.TenantId, p.Sku }).IsUnique();

        // Kind-scoped slots (T3c.4): candidates of one item kind.
        builder.HasIndex(p => new { p.TenantId, p.Kind });
        // jsonb containment and key-existence queries on attributes (e.g. attributes @> '{"olfactoryFamily":["Ambery"]}').
        builder.HasIndex(p => p.Attributes).HasMethod("gin");
    }
}

/// <summary>
/// <c>product_embedding</c>: one 512-dimension vector per product, with the model and the embedding-text hash
/// it was computed from.
/// </summary>
internal sealed class ProductEmbeddingConfiguration : IEntityTypeConfiguration<ProductEmbedding>
{
    // As for memory_fact: Core keeps ReadOnlyMemory<float> (no Pgvector there); the column is vector(512).
    private static readonly ValueConverter<ReadOnlyMemory<float>, Vector> EmbeddingConverter = new(
        value => new Vector(value),
        vector => vector.Memory);

    private static readonly ValueComparer<ReadOnlyMemory<float>> EmbeddingComparer = new(
        (a, b) => EmbeddingEquals(a, b),
        value => value.Length,
        value => new ReadOnlyMemory<float>(value.ToArray()));

    private static bool EmbeddingEquals(ReadOnlyMemory<float> a, ReadOnlyMemory<float> b) => a.Span.SequenceEqual(b.Span);

    public void Configure(EntityTypeBuilder<ProductEmbedding> builder)
    {
        builder.ToTable("product_embedding");
        builder.HasKey(e => e.ProductId);
        builder.Property(e => e.ProductId).ValueGeneratedNever();
        builder.Property(e => e.Model).HasMaxLength(128);
        builder.Property(e => e.TextHash).HasMaxLength(64);
        builder.Property(e => e.Embedding)
            .HasColumnType($"vector({ProductEmbedding.EmbeddingDimensions})")
            .HasConversion(EmbeddingConverter, EmbeddingComparer);

        builder.HasOne<Tenant>().WithMany().HasForeignKey(e => e.TenantId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Product>().WithOne().HasForeignKey<ProductEmbedding>(e => e.ProductId).OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(e => e.TenantId);

        // Candidate search by profile embedding (cosine distance, `embedding <=> @q`), filtered by tenant (§5.2).
        builder.HasIndex(e => e.Embedding)
            .HasMethod("hnsw")
            .HasOperators("vector_cosine_ops");
    }
}
