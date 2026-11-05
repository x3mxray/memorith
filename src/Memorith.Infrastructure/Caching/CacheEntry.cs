using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Memorith.Infrastructure.Caching;

/// <summary>
/// A row of the UNLOGGED <c>cache_entry</c> table, the default L2 for HybridCache. Mapped in the EF model
/// only so migrations create and track the table; reads and writes go through
/// <see cref="PostgresDistributedCache"/> with plain Npgsql. Deliberately not <c>ITenantOwned</c>: the key
/// carries the tenant (<see cref="CacheKeys"/>), so the tenant query filter does not apply.
/// </summary>
internal sealed class CacheEntry
{
    public required string Key { get; set; }

    public required byte[] Value { get; set; }

    /// <summary>When the entry stops being readable: the sliding deadline, capped at the absolute one.</summary>
    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>Sliding window in whole seconds, or null for an entry with only an absolute expiry.</summary>
    public int? SlidingSeconds { get; set; }

    /// <summary>Hard limit that sliding renewals never pass, or null for a sliding-only entry.</summary>
    public DateTimeOffset? AbsoluteExpiresAt { get; set; }
}

internal sealed class CacheEntryConfiguration : IEntityTypeConfiguration<CacheEntry>
{
    public void Configure(EntityTypeBuilder<CacheEntry> builder)
    {
        // UNLOGGED: no WAL, cheap writes; the table is emptied after a crash, which is harmless for a cache.
        builder.ToTable("cache_entry").IsUnlogged();
        builder.HasKey(e => e.Key);
        builder.Property(e => e.Key).HasColumnType("text");
        builder.Property(e => e.Value).HasColumnType("bytea");

        // The cleanup service deletes by expires_at.
        builder.HasIndex(e => e.ExpiresAt);
    }
}
