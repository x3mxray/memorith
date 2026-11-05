using System.Diagnostics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace Memorith.Infrastructure.Caching;

/// <summary>
/// Deletes expired <c>cache_entry</c> rows: once at start, then every
/// <see cref="PostgresCacheOptions.CleanupInterval"/>. Safe in several processes at once: each batch
/// locks its rows with <c>FOR UPDATE SKIP LOCKED</c>, so concurrent cleaners split the work instead of
/// waiting for each other or for readers.
/// </summary>
internal sealed partial class PostgresCacheCleanupService(
    PostgresCacheDataSource dataSource,
    IOptions<CacheOptions> options,
    TimeProvider timeProvider,
    CacheTelemetry telemetry,
    ILogger<PostgresCacheCleanupService> logger) : BackgroundService
{
    private const string DeleteSql = """
        DELETE FROM cache_entry
        WHERE key IN (
            SELECT key FROM cache_entry
            WHERE expires_at <= $1
            LIMIT $2
            FOR UPDATE SKIP LOCKED)
        """;

    /// <summary>Deletes every row that expired at or before now and returns how many were deleted.</summary>
    public async Task<long> DeleteExpiredAsync(CancellationToken cancellationToken)
    {
        using var activity = CacheTelemetry.ActivitySource.StartActivity("cache.cleanup");
        var batchSize = Math.Max(1, options.Value.Postgres.CleanupBatchSize);
        var now = timeProvider.GetUtcNow().ToUniversalTime();
        long total = 0;
        int deleted;
        try
        {
            do
            {
                await using var command = dataSource.DataSource.CreateCommand(DeleteSql);
                command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = now });
                command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Integer, Value = batchSize });
                deleted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                total += deleted;
            }
            while (deleted == batchSize && !cancellationToken.IsCancellationRequested);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw;
        }

        telemetry.CleanupDeleted.Add(total);
        activity?.SetTag("memorith.cache.deleted", total);
        return total;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = options.Value.Postgres.CleanupInterval;
        if (interval <= TimeSpan.Zero)
        {
            interval = TimeSpan.FromMinutes(5);
        }

        using var timer = new PeriodicTimer(interval, timeProvider);
        do
        {
            try
            {
                var deleted = await DeleteExpiredAsync(stoppingToken).ConfigureAwait(false);
                LogCleaned(logger, deleted);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // A failed run (database down, table not migrated yet) must not stop the host; the next tick retries.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogFailed(logger, ex);
            }
        }
        while (await WaitAsync(timer, stoppingToken).ConfigureAwait(false));
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken stoppingToken)
    {
        try
        {
            return await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Deleted {Count} expired cache entries")]
    private static partial void LogCleaned(ILogger logger, long count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cache cleanup failed; retrying at the next interval")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
