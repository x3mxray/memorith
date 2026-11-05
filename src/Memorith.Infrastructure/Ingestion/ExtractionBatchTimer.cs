using Memorith.Core.Ingestion;
using Memorith.Core.Messages;
using Memorith.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Memorith.Infrastructure.Ingestion;

/// <summary>
/// The batch timer: every <see cref="BatchOptions.TimerInterval"/> it finds open batches whose
/// <c>due_at</c> has passed (session ended or <c>MaxAge</c> reached), across all tenants, and publishes an
/// <see cref="ExtractionBatchDue"/> for each through the outbox. The guest's own handler then closes the batch
/// in the guest's partition, so closing stays ordered with the guest's signals.
/// </summary>
/// <remarks>
/// A timer table (the <c>due_at</c> column) rather than Wolverine scheduled messages: the due time moves with
/// every signal of the guest, which would otherwise mean one scheduled message per signal, and the scan is a
/// single indexed query. Rows are locked with <c>FOR UPDATE SKIP LOCKED</c> and re-armed by
/// <see cref="BatchOptions.TimerRetryDelay"/> in the same transaction, so several pods never publish the same
/// notice twice; a notice that is lost or not handled yet is simply published again after the delay.
/// </remarks>
internal sealed partial class ExtractionBatchTimer(
    IServiceScopeFactory scopeFactory,
    IOptions<IngestionOptions> options,
    TimeProvider clock,
    ILogger<ExtractionBatchTimer> logger) : BackgroundService
{
    /// <summary>Publishes a due notice for every open batch due at or before now; returns how many.</summary>
    public async Task<int> PublishDueAsync(CancellationToken cancellationToken)
    {
        using var activity = IngestionTelemetry.ActivitySource.StartActivity("ingestion.batch_timer");
        var batchSize = Math.Max(1, options.Value.Batch.TimerBatchSize);
        var total = 0;
        int published;
        do
        {
            published = await PublishBatchAsync(batchSize, cancellationToken).ConfigureAwait(false);
            total += published;
        }
        while (published == batchSize && !cancellationToken.IsCancellationRequested);

        activity?.SetTag("memorith.ingestion.batches_due", total);
        return total;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = options.Value.Batch.TimerInterval;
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
            // A fresh scope per attempt, so a retry never resends envelopes from a failed attempt. A system job:
            // no tenant in scope, so the tenant filter is ignored explicitly; each notice carries its row's tenant.
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
            var publisher = scope.ServiceProvider.GetRequiredService<IMessagePublisher>();
            await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

            var now = clock.GetUtcNow();
            var open = SnakeCaseEnumConverter<ExtractionBatchStatus>.ToDatabase(ExtractionBatchStatus.Open);
            var due = await db.ExtractionBatches
                .FromSql($"""
                    SELECT * FROM extraction_batch
                    WHERE status = {open} AND due_at <= {now}
                    ORDER BY due_at
                    LIMIT {batchSize}
                    FOR UPDATE SKIP LOCKED
                    """)
                .IgnoreQueryFilters([MemorithDbContext.TenantFilter])
                .AsTracking()
                .ToListAsync(ct)
                .ConfigureAwait(false);

            foreach (var batch in due)
            {
                var dueAt = batch.DueAt;
                batch.Rearm(now + options.Value.Batch.TimerRetryDelay);
                await publisher.PublishAsync(new ExtractionBatchDue(batch.TenantId, batch.GuestId, batch.Id, dueAt)).ConfigureAwait(false);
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "The extraction batch timer failed; retrying at the next interval")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
