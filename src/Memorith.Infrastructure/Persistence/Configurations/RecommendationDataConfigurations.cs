using Memorith.Core.RecommendationData;
using Memorith.Core.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Memorith.Infrastructure.Persistence.Configurations;

/// <summary>
/// <c>co_purchase</c>: both directions of every kept pair. The primary key <c>(tenant_id, product_a, product_b)</c>
/// serves "neighbours of a product" as a range scan; products are SKUs, with no foreign key to <c>product</c>
/// (an order may name a product the catalog does not have yet, and the read side filters live).
/// </summary>
internal sealed class CoPurchaseConfiguration : IEntityTypeConfiguration<CoPurchase>
{
    public void Configure(EntityTypeBuilder<CoPurchase> builder)
    {
        builder.ToTable("co_purchase");
        builder.HasKey(c => new { c.TenantId, c.ProductA, c.ProductB });
        builder.Property(c => c.ProductA).HasMaxLength(CoPurchase.MaxSkuLength);
        builder.Property(c => c.ProductB).HasMaxLength(CoPurchase.MaxSkuLength);

        builder.HasOne<Tenant>().WithMany().HasForeignKey(c => c.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}

/// <summary><c>popular_items</c>: one ranked list per tenant and scope.</summary>
internal sealed class PopularItemsConfiguration : IEntityTypeConfiguration<PopularItems>
{
    public void Configure(EntityTypeBuilder<PopularItems> builder)
    {
        builder.ToTable("popular_items");
        builder.HasKey(p => new { p.TenantId, p.Scope });
        builder.Property(p => p.Scope).HasMaxLength(PopularScope.MaxLength);
        builder.Property(p => p.Items).HasColumnType("jsonb");

        builder.HasOne<Tenant>().WithMany().HasForeignKey(p => p.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}
