using Memorith.Core.Catalog;
using Memorith.Core.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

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
        builder.Ignore(p => p.IsAvailable);

        builder.HasOne<Tenant>().WithMany().HasForeignKey(p => p.TenantId).OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(p => new { p.TenantId, p.Sku }).IsUnique();
        // jsonb containment and key-existence queries on attributes (e.g. attributes @> '{"olfactoryFamily":["Ambery"]}').
        builder.HasIndex(p => p.Attributes).HasMethod("gin");
    }
}
