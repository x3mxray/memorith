using Microsoft.EntityFrameworkCore;

namespace Memorith.Admin.Identity;

/// <summary>Applies pending migrations of <see cref="AdminIdentityDbContext"/> (schema <c>admin_identity</c>).</summary>
public static class AdminIdentityMigrator
{
    public static async Task MigrateAsync(IServiceProvider services, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);

        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AdminIdentityDbContext>();
        await db.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
    }
}
