using Memorith.Core.Access;
using Microsoft.EntityFrameworkCore;

namespace Memorith.Infrastructure.Persistence;

/// <summary>
/// Key lookup for authentication. It runs before the request has a tenant (the key is what decides the
/// tenant), so it is the one tenant-owned query that opts out of the tenant filter, and it matches only on
/// the key hash.
/// </summary>
internal sealed class ApiClientStore(MemorithDbContext db) : IApiClientStore
{
    public Task<ApiClient?> FindActiveByKeyHashAsync(byte[] keyHash, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keyHash);
        return db.ApiClients
            .IgnoreQueryFilters([MemorithDbContext.TenantFilter])
            .AsNoTracking()
            .Where(c => c.KeyHash == keyHash && c.RevokedAt == null)
            .SingleOrDefaultAsync(cancellationToken);
    }
}
