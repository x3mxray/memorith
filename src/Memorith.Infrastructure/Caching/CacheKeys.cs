using System.Globalization;

namespace Memorith.Infrastructure.Caching;

/// <summary>
/// Cache key convention. The cache is shared by all tenants and is not covered by the tenant query
/// filter, so tenant isolation comes from the key: every tenant-scoped key starts with
/// <c>t:{tenantId}:</c>, followed by an area and the area's own parts, e.g.
/// <c>t:6f1c…:reco:{guestId:N}:{slot}:{profileHash}</c> (the session cache of recommendation lists). Global
/// (cross-tenant) keys start with <c>g:</c>.
/// </summary>
public static class CacheKeys
{
    /// <summary>Builds <c>t:{tenantId}:{part1}:{part2}...</c>.</summary>
    public static string ForTenant(Guid tenantId, params ReadOnlySpan<string> parts)
    {
        if (tenantId == Guid.Empty)
        {
            throw new ArgumentException("A tenant-scoped cache key needs a tenant id.", nameof(tenantId));
        }

        if (parts.IsEmpty)
        {
            throw new ArgumentException("A cache key needs at least one part after the tenant.", nameof(parts));
        }

        return "t:" + tenantId.ToString("D", CultureInfo.InvariantCulture) + ":" + string.Join(':', parts);
    }

    /// <summary>Builds <c>g:{part1}:{part2}...</c> for data that is the same for every tenant.</summary>
    public static string Global(params ReadOnlySpan<string> parts)
    {
        if (parts.IsEmpty)
        {
            throw new ArgumentException("A cache key needs at least one part.", nameof(parts));
        }

        return "g:" + string.Join(':', parts);
    }
}
