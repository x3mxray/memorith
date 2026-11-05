namespace Memorith.Infrastructure.Caching;

/// <summary>Which shared (L2) cache backs <c>HybridCache</c> (ADR-0006).</summary>
public enum CacheL2
{
    /// <summary>The UNLOGGED <c>cache_entry</c> table in the Memorith Postgres database. The default.</summary>
    Postgres,

    /// <summary>Valkey (or any Redis-protocol server) from the connection string <c>valkey</c>.</summary>
    Valkey,

    /// <summary>No shared cache: each process has its in-memory L1 only.</summary>
    None,
}

/// <summary>
/// The <c>Cache</c> configuration section.
/// Cache entries are not tenant-owned rows, so every key must carry its tenant: <c>t:{tenantId}:{area}:...</c>
/// (see <see cref="CacheKeys"/>).
/// </summary>
public sealed class CacheOptions
{
    public const string SectionName = "Cache";

    /// <summary><c>postgres</c> (default), <c>valkey</c> or <c>none</c>.</summary>
    public CacheL2 L2 { get; set; } = CacheL2.Postgres;

    /// <summary>Default lifetime of a <c>HybridCache</c> entry in L2 (and the upper bound for L1).</summary>
    public TimeSpan DefaultExpiration { get; set; } = TimeSpan.FromMinutes(20);

    /// <summary>
    /// Default lifetime in the in-memory L1. Kept short because L1 is per process and is not invalidated
    /// across pods. Capped at <see cref="DefaultExpiration"/>.
    /// </summary>
    public TimeSpan LocalExpiration { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Largest value HybridCache will cache, in bytes.</summary>
    public long MaximumPayloadBytes { get; set; } = 1024 * 1024;

    public PostgresCacheOptions Postgres { get; set; } = new();

    public ValkeyCacheOptions Valkey { get; set; } = new();
}

/// <summary>The <c>Cache:Postgres</c> section, used when <see cref="CacheOptions.L2"/> is <c>postgres</c>.</summary>
public sealed class PostgresCacheOptions
{
    /// <summary>Connection string name (<c>ConnectionStrings:{name}</c>) of the Memorith database.</summary>
    public string ConnectionStringName { get; set; } = "memorith";

    /// <summary>Sliding expiry used when an entry is written with neither an absolute nor a sliding expiry.</summary>
    public TimeSpan DefaultSlidingExpiration { get; set; } = TimeSpan.FromMinutes(20);

    /// <summary>Whether this process runs the expired-row cleanup. Safe to run in several processes at once.</summary>
    public bool CleanupEnabled { get; set; } = true;

    /// <summary>How often expired rows are deleted.</summary>
    public TimeSpan CleanupInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Rows deleted per statement, so a cleanup never holds many row locks at once.</summary>
    public int CleanupBatchSize { get; set; } = 5000;
}

/// <summary>The <c>Cache:Valkey</c> section, used when <see cref="CacheOptions.L2"/> is <c>valkey</c>.</summary>
public sealed class ValkeyCacheOptions
{
    /// <summary>Connection string name (<c>ConnectionStrings:{name}</c>), provided by the AppHost.</summary>
    public string ConnectionStringName { get; set; } = "valkey";

    /// <summary>Prefix added to every key, so several applications can share one server.</summary>
    public string InstanceName { get; set; } = "memorith:";
}
