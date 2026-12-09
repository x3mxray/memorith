using Memorith.Core.Messages;
using Memorith.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Memorith.Infrastructure.Cdp;

/// <summary>
/// The CDP sync retry timer: every <see cref="CdpSyncRoleOptions.TimerInterval"/> it finds failed syncs whose
/// <c>retry_at</c> has passed, across all tenants, and publishes a <see cref="CdpSyncDue"/> for each through the outbox.
/// The guest's own handler syncs again in the guest's partition.
/// </summary>
/// <remarks>
/// The timer-table pattern of the profile embedding timer: rows are locked with <c>FOR UPDATE SKIP LOCKED</c> and
/// re-armed by <see cref="CdpSyncRoleOptions.MaxRetryDelay"/> in the same transaction, so several pods never publish
/// the same notice twice, and a lost notice is published again. The sync itself sets the next <c>retry_at</c> (with
/// backoff) or clears it on success.
/// </remarks>
internal sealed partial class CdpSyncRetryTimer(
    IServiceScopeFactory scopeFactory,
    IOptions<CdpSyncOptions> options,
    CdpSyncTelemetry telemetry,
    TimeProvider clock,
    ILogger<CdpSyncRetryTimer> logger) : BackgroundService
{
    /// <summary>Publishes a retry for every failed sync due at or before now; returns how many.</summary>
    public async Task<int> PublishDueAsync(CancellationToken cancellationToken)
    {
        using var activity = CdpSyncTelemetry.ActivitySource.StartActivity("cdp.sync_retry_timer");
        var batchSize = Math.Max(1, options.Value.Sync.TimerBatchSize);
        var total = 0;
        int published;
        do
        {
            published = await PublishBatchAsync(batchSize, cancellationToken).ConfigureAwait(false);
            total += published;
        }
        while (published == batchSize && !cancellationToken.IsCancellationRequested);

        activity?.SetTag("memorith.cdp.retries_due", total);
        telemetry.RetriesDue(total);
        return total;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = options.Value.Sync.TimerInterval;
        using var timer = new PeriodicTimer(interval > TimeSpan.Zero ? interval : TimeSpan.FromSeconds(15), clock);
        do
        {
            try
            {
                await PublishDueAsync(stoppingToken).ConfigureAwait(false);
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

    private async Task<int> PublishBatchAsync(int batchSize, CancellationToken cancellationToken)
    {
        await using var outer = scopeFactory.CreateAsyncScope();
        var strategy = outer.ServiceProvider.GetRequiredService<MemorithDbContext>().Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async ct =>
        {
            // A fresh scope per attempt; a system job with no tenant in scope, so the tenant filter is ignored
            // explicitly and each notice carries its row's tenant.
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
            var publisher = scope.ServiceProvider.GetRequiredService<IMessagePublisher>();
            await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

            var now = clock.GetUtcNow();
            var due = await db.CdpSyncStates
                .FromSql($"""
                    SELECT * FROM cdp_sync_state
                    WHERE retry_at IS NOT NULL AND retry_at <= {now}
                    ORDER BY retry_at
                    LIMIT {batchSize}
                    FOR UPDATE SKIP LOCKED
                    """)
                .IgnoreQueryFilters([MemorithDbContext.TenantFilter])
                .AsTracking()
                .ToListAsync(ct)
                .ConfigureAwait(false);

            foreach (var state in due)
            {
                var dueAt = state.RetryAt!.Value;
                state.Rearm(now + options.Value.Sync.MaxRetryDelay);
                await publisher.PublishAsync(new CdpSyncDue(state.TenantId, state.GuestId, dueAt)).ConfigureAwait(false);
            }

            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(ct).ConfigureAwait(false);
            return due.Count;
        }, cancellationToken).ConfigureAwait(false);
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "The CDP sync retry timer failed; retrying at the next interval")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
