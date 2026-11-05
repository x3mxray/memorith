using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace Memorith.Infrastructure.Caching;

/// <summary>
/// <see cref="IDistributedCache"/> on the UNLOGGED <c>cache_entry</c> table (ADR-0006). Each call is one
/// round trip on the primary key. Time comes from <see cref="TimeProvider"/>, never from the database
/// clock, so expiry is testable and consistent across pods.
/// </summary>
/// <remarks>
/// Expiry semantics follow the other <see cref="IDistributedCache"/> implementations:
/// <list type="bullet">
/// <item>An entry is readable while <c>expires_at &gt; now</c>.</item>
/// <item>With a sliding expiry, <c>expires_at = min(now + sliding, absolute_expires_at)</c>, renewed by
/// every hit on <see cref="GetAsync"/> and by <see cref="RefreshAsync"/>. Sliding windows are stored in whole
/// seconds (rounded up).</item>
/// <item>With neither expiry set, <see cref="PostgresCacheOptions.DefaultSlidingExpiration"/> applies.</item>
/// </list>
/// Expired rows are invisible immediately and deleted later by <see cref="PostgresCacheCleanupService"/>.
/// </remarks>
internal sealed class PostgresDistributedCache(
    PostgresCacheDataSource dataSource,
    IOptions<CacheOptions> options,
    TimeProvider timeProvider) : IDistributedCache
{
    // A hit returns the value and, for sliding entries only, moves expires_at forward in the same statement.
    private const string GetSql = """
        WITH hit AS (
            SELECT key, value, sliding_seconds, absolute_expires_at
            FROM cache_entry
            WHERE key = $1 AND expires_at > $2
        ), renewed AS (
            UPDATE cache_entry AS c
            SET expires_at = LEAST($2 + make_interval(secs => hit.sliding_seconds),
                                   COALESCE(hit.absolute_expires_at, 'infinity'::timestamptz))
            FROM hit
            WHERE c.key = hit.key AND hit.sliding_seconds IS NOT NULL
        )
        SELECT value FROM hit
        """;

    private const string RefreshSql = """
        UPDATE cache_entry
        SET expires_at = LEAST($2 + make_interval(secs => sliding_seconds),
                               COALESCE(absolute_expires_at, 'infinity'::timestamptz))
        WHERE key = $1 AND expires_at > $2 AND sliding_seconds IS NOT NULL
        """;

    private const string SetSql = """
        INSERT INTO cache_entry (key, value, expires_at, sliding_seconds, absolute_expires_at)
        VALUES ($1, $2, $3, $4, $5)
        ON CONFLICT (key) DO UPDATE
        SET value = EXCLUDED.value,
            expires_at = EXCLUDED.expires_at,
            sliding_seconds = EXCLUDED.sliding_seconds,
            absolute_expires_at = EXCLUDED.absolute_expires_at
        """;

    private const string RemoveSql = "DELETE FROM cache_entry WHERE key = $1";

    public byte[]? Get(string key)
    {
        using var command = CreateGet(key);
        return command.ExecuteScalar() as byte[];
    }

    public async Task<byte[]?> GetAsync(string key, CancellationToken token = default)
    {
        await using var command = CreateGet(key);
        return await command.ExecuteScalarAsync(token).ConfigureAwait(false) as byte[];
    }

    public void Set(string key, byte[] value, DistributedCacheEntryOptions options)
    {
        using var command = CreateSet(key, value, options);
        command.ExecuteNonQuery();
    }

    public async Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default)
    {
        await using var command = CreateSet(key, value, options);
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    public void Refresh(string key)
    {
        using var command = CreateRefresh(key);
        command.ExecuteNonQuery();
    }

    public async Task RefreshAsync(string key, CancellationToken token = default)
    {
        await using var command = CreateRefresh(key);
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    public void Remove(string key)
    {
        using var command = CreateRemove(key);
        command.ExecuteNonQuery();
    }

    public async Task RemoveAsync(string key, CancellationToken token = default)
    {
        await using var command = CreateRemove(key);
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    private NpgsqlCommand CreateGet(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var command = dataSource.DataSource.CreateCommand(GetSql);
        command.Parameters.Add(Text(key));
        command.Parameters.Add(Timestamp(timeProvider.GetUtcNow()));
        return command;
    }

    private NpgsqlCommand CreateRefresh(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var command = dataSource.DataSource.CreateCommand(RefreshSql);
        command.Parameters.Add(Text(key));
        command.Parameters.Add(Timestamp(timeProvider.GetUtcNow()));
        return command;
    }

    private NpgsqlCommand CreateRemove(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var command = dataSource.DataSource.CreateCommand(RemoveSql);
        command.Parameters.Add(Text(key));
        return command;
    }

    private NpgsqlCommand CreateSet(string key, byte[] value, DistributedCacheEntryOptions entryOptions)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(entryOptions);

        var now = timeProvider.GetUtcNow();
        var expiry = Expiry.Compute(now, entryOptions, options.Value.Postgres.DefaultSlidingExpiration);

        var command = dataSource.DataSource.CreateCommand(SetSql);
        command.Parameters.Add(Text(key));
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Bytea, Value = value });
        command.Parameters.Add(Timestamp(expiry.ExpiresAt));
        command.Parameters.Add(new NpgsqlParameter
        {
            NpgsqlDbType = NpgsqlDbType.Integer,
            Value = expiry.SlidingSeconds is { } seconds ? seconds : DBNull.Value,
        });
        command.Parameters.Add(new NpgsqlParameter
        {
            NpgsqlDbType = NpgsqlDbType.TimestampTz,
            Value = expiry.AbsoluteExpiresAt is { } absolute ? absolute.ToUniversalTime() : DBNull.Value,
        });
        return command;
    }

    private static NpgsqlParameter Text(string value) => new() { NpgsqlDbType = NpgsqlDbType.Text, Value = value };

    private static NpgsqlParameter Timestamp(DateTimeOffset value) =>
        new() { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = value.ToUniversalTime() };

    /// <summary>The stored expiry of one entry, derived from <see cref="DistributedCacheEntryOptions"/>.</summary>
    internal readonly record struct Expiry(DateTimeOffset ExpiresAt, int? SlidingSeconds, DateTimeOffset? AbsoluteExpiresAt)
    {
        public static Expiry Compute(DateTimeOffset now, DistributedCacheEntryOptions options, TimeSpan defaultSliding)
        {
            DateTimeOffset? absolute = options.AbsoluteExpiration
                ?? (options.AbsoluteExpirationRelativeToNow is { } relative ? now + relative : null);
            if (absolute is { } a && a <= now)
            {
                throw new ArgumentOutOfRangeException(nameof(options), absolute, "The absolute expiration value must be in the future.");
            }

            var sliding = options.SlidingExpiration ?? (absolute is null ? defaultSliding : null);
            if (sliding is not { } s)
            {
                return new Expiry(absolute!.Value, null, absolute);
            }

            if (s <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(options), s, "The sliding expiration value must be positive.");
            }

            var seconds = (int)Math.Min(Math.Ceiling(s.TotalSeconds), int.MaxValue);
            var slidingDeadline = now + TimeSpan.FromSeconds(seconds);
            var expiresAt = absolute is { } cap && cap < slidingDeadline ? cap : slidingDeadline;
            return new Expiry(expiresAt, seconds, absolute);
        }
    }
}
