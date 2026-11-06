using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Memorith.Admin.Identity;

/// <summary>
/// ASP.NET Core Identity store for staff accounts (ADR-0013). Lives in its own schema, <see cref="Schema"/>, with its
/// own migrations (<c>Identity/Migrations</c>) and migrations history table, so it can move to another database by
/// changing only the connection string. Only Memorith.Admin references it; the API and the workers cannot.
/// </summary>
public sealed class AdminIdentityDbContext(DbContextOptions<AdminIdentityDbContext> options)
    : IdentityDbContext<AdminUser>(options)
{
    public const string Schema = "admin_identity";

    /// <summary>Fixed ids, so the role rows are seeded by the migration and stay stable across databases.</summary>
    internal static readonly IReadOnlyDictionary<string, string> RoleIds = new Dictionary<string, string>
    {
        [AdminRoles.Viewer] = "0b6f2f4e-6a51-4b8e-9d0a-1f4c7c1e0a01",
        [AdminRoles.Editor] = "0b6f2f4e-6a51-4b8e-9d0a-1f4c7c1e0a02",
        [AdminRoles.PrivacyOfficer] = "0b6f2f4e-6a51-4b8e-9d0a-1f4c7c1e0a03",
        [AdminRoles.Admin] = "0b6f2f4e-6a51-4b8e-9d0a-1f4c7c1e0a04",
    };

    protected override void OnModelCreating(ModelBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        base.OnModelCreating(builder);

        builder.HasDefaultSchema(Schema);

        builder.Entity<AdminUser>().ToTable("users");
        builder.Entity<IdentityRole>().ToTable("roles");
        builder.Entity<IdentityUserRole<string>>().ToTable("user_roles");
        builder.Entity<IdentityUserClaim<string>>().ToTable("user_claims");
        builder.Entity<IdentityUserLogin<string>>().ToTable("user_logins");
        builder.Entity<IdentityUserToken<string>>().ToTable("user_tokens");
        builder.Entity<IdentityRoleClaim<string>>().ToTable("role_claims");

        builder.Entity<IdentityRole>().HasData(AdminRoles.All.Select(role => new IdentityRole(role)
        {
            Id = RoleIds[role],
            NormalizedName = role.ToUpperInvariant(),
            ConcurrencyStamp = RoleIds[role],
        }));
    }
}
