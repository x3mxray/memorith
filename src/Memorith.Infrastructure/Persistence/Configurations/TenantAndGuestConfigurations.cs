using Memorith.Core.Guests;
using Memorith.Core.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Memorith.Infrastructure.Persistence.Configurations;

internal sealed class TenantConfiguration : IEntityTypeConfiguration<Tenant>
{
    public void Configure(EntityTypeBuilder<Tenant> builder)
    {
        builder.ToTable("tenant");
        builder.HasKey(t => t.Id);
        builder.Property(t => t.Id).ValueGeneratedNever();
        builder.Property(t => t.Name).HasMaxLength(200);
        builder.Property(t => t.Settings).HasColumnType("jsonb").HasDefaultValueSql("'{}'::jsonb");
    }
}

internal sealed class GuestConfiguration : IEntityTypeConfiguration<Guest>
{
    public void Configure(EntityTypeBuilder<Guest> builder)
    {
        builder.ToTable("guest");
        builder.HasKey(g => g.Id);
        builder.Property(g => g.Id).ValueGeneratedNever();
        builder.Property(g => g.Status).HasConversion(new SnakeCaseEnumConverter<GuestStatus>()).HasMaxLength(16);

        builder.HasOne<Tenant>().WithMany().HasForeignKey(g => g.TenantId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Guest>().WithMany().HasForeignKey(g => g.MergedInto).OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(g => new { g.TenantId, g.LastSeenAt });
    }
}

internal sealed class IdentityLinkConfiguration : IEntityTypeConfiguration<IdentityLink>
{
    public void Configure(EntityTypeBuilder<IdentityLink> builder)
    {
        builder.ToTable("identity_link");
        builder.HasKey(l => l.Id);
        builder.Property(l => l.Id).ValueGeneratedNever();
        // A built-in kind or a configured identity provider's name (ADR-0019).
        builder.Property(l => l.Kind).HasConversion(k => k.Name, v => new IdentityKind(v)).HasMaxLength(IdentityKind.MaxLength);
        builder.Property(l => l.Value).HasMaxLength(512);

        builder.HasOne<Tenant>().WithMany().HasForeignKey(l => l.TenantId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Guest>().WithMany().HasForeignKey(l => l.GuestId).OnDelete(DeleteBehavior.Cascade);

        // One external identifier resolves to exactly one guest per tenant.
        builder.HasIndex(l => new { l.TenantId, l.Kind, l.Value }).IsUnique();
        builder.HasIndex(l => l.GuestId);
    }
}

internal sealed class ConsentConfiguration : IEntityTypeConfiguration<Consent>
{
    public void Configure(EntityTypeBuilder<Consent> builder)
    {
        builder.ToTable("consent");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).ValueGeneratedNever();
        builder.Property(c => c.Purpose).HasConversion(new SnakeCaseEnumConverter<ConsentPurpose>()).HasMaxLength(32);
        builder.Property(c => c.Source).HasMaxLength(64);

        builder.HasOne<Tenant>().WithMany().HasForeignKey(c => c.TenantId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Guest>().WithMany().HasForeignKey(c => c.GuestId).OnDelete(DeleteBehavior.Cascade);

        // Current state: one row per guest and purpose.
        builder.HasIndex(c => new { c.TenantId, c.GuestId, c.Purpose }).IsUnique();
        builder.HasIndex(c => c.GuestId);
    }
}
