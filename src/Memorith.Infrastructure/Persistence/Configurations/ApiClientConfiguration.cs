using Memorith.Core.Access;
using Memorith.Core.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Memorith.Infrastructure.Persistence.Configurations;

internal sealed class ApiClientConfiguration : IEntityTypeConfiguration<ApiClient>
{
    public void Configure(EntityTypeBuilder<ApiClient> builder)
    {
        builder.ToTable("api_client");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).ValueGeneratedNever();
        builder.Property(c => c.Name).HasMaxLength(200);
        builder.Property(c => c.KeyHash).HasMaxLength(ApiKeys.HashLength);
        builder.Property(c => c.KeyPrefix).HasMaxLength(ApiKeys.DisplayPrefixLength);
        builder.Property(c => c.Scopes).HasColumnType("text[]");
        builder.Ignore(c => c.IsActive);

        builder.HasOne<Tenant>().WithMany().HasForeignKey(c => c.TenantId).OnDelete(DeleteBehavior.Restrict);

        // Authentication looks a key up by its hash, before the tenant is known.
        builder.HasIndex(c => c.KeyHash).IsUnique();
        builder.HasIndex(c => c.TenantId);
    }
}
