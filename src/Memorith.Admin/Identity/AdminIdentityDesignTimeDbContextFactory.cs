using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Memorith.Admin.Identity;

/// <summary>
/// Lets <c>dotnet ef migrations add &lt;Name&gt; --project src/Memorith.Admin --context AdminIdentityDbContext
/// --output-dir Identity/Migrations</c> build the model without starting the web host. Adding a migration does not
/// connect to the database.
/// </summary>
internal sealed class AdminIdentityDesignTimeDbContextFactory : IDesignTimeDbContextFactory<AdminIdentityDbContext>
{
    public AdminIdentityDbContext CreateDbContext(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("MEMORITH_CONNECTION")
            ?? "Host=localhost;Database=memorith;Username=postgres";

        var options = new DbContextOptionsBuilder<AdminIdentityDbContext>();
        AdminIdentityExtensions.ConfigureDbContext(options, connectionString);
        return new AdminIdentityDbContext(options.Options);
    }
}
