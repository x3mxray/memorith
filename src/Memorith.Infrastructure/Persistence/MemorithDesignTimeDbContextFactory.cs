using Memorith.Core.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Memorith.Infrastructure.Persistence;

/// <summary>
/// Lets <c>dotnet ef</c> build the model without starting an application host. Adding a migration does
/// not connect to the database; <c>dotnet ef database update</c> uses <c>MEMORITH_CONNECTION</c> when set.
/// </summary>
internal sealed class MemorithDesignTimeDbContextFactory : IDesignTimeDbContextFactory<MemorithDbContext>
{
    public MemorithDbContext CreateDbContext(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("MEMORITH_CONNECTION")
            ?? "Host=localhost;Database=memorith;Username=postgres";

        var options = new DbContextOptionsBuilder<MemorithDbContext>();
        PersistenceExtensions.ConfigureDbContext(options, connectionString);
        return new MemorithDbContext(options.Options, new TenantContext());
    }
}
