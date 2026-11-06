using Memorith.Core.Messages;
using Memorith.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Memorith.Infrastructure.Profiles;

/// <summary>
/// The profile embedding timer: every <see cref="GuestProfileOptions.TimerInterval"/> it finds profiles whose
/// deferred embedding is due (<c>embedding_due_at</c> passed, set when the AI budget was used up), across all
/// tenants, and publishes a <see cref="GuestProfileRefreshDue"/> for each through the outbox. The guest's own handler
/// rebuilds the profile in the guest's partition.
/// </summary>
/// <remarks>
/// The same timer-table pattern as the extraction batch timer: rows are locked with <c>FOR UPDATE SKIP LOCKED</c> and
/// re-armed by <see cref="GuestProfileOptions.EmbeddingRetryDelay"/> in the same transaction, so several pods never
/// publish the same notice twice, and a notice that is lost or still fails is published again after the delay. A
/// successful build clears <c>embedding_due_at</c>.
/// </remarks>
internal sealed partial class GuestProfileEmbeddingTimer(
    IServiceScopeFactory scopeFactory,
    IOptions<GuestProfileOptions> options,
    GuestProfileTelemetry telemetry,
    TimeProvider clock,
    ILogger<GuestProfileEmbeddingTimer> logger) : BackgroundService
{
    /// <summary>Publishes a refresh notice for every profile due at or before now; returns how many.</summary>
    public async Task<int> PublishDueAsync(CancellationToken cancellationToken)
    {
        using var activity = GuestProfileTelemetry.ActivitySource.StartActivity("profile.embedding_timer");
        var batchSize = Math.Max(1, options.Value.TimerBatchSize);
        var total = 0;
        int published;
        do
        {
            published = await PublishBatchAsync(batchSize, cancellationToken).ConfigureAwait(false);
            total += published;
        }
        while (published == batchSize && !cancellationToken.IsCancellationRequested);

        activity?.SetTag("memorith.profile.refreshes_due", total);
        telemetry.RefreshesDue(total);
        return total;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = options.Value.TimerInterval;
        using var timer = new PeriodicTimer(interval > TimeSpan.Zero ? interval : TimeSpan.FromMinutes(1), clock);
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
            var due = await db.GuestProfiles
                .FromSql($"""
                    SELECT * FROM guest_profile
                    WHERE embedding_due_at IS NOT NULL AND embedding_due_at <= {now}
                    ORDER BY embedding_due_at
                    LIMIT {batchSize}
                    FOR UPDATE SKIP LOCKED
                    """)
                .IgnoreQueryFilters([MemorithDbContext.TenantFilter])
                .AsTracking()
                .ToListAsync(ct)
                .ConfigureAwait(false);

            foreach (var profile in due)
            {
                var dueAt = profile.EmbeddingDueAt!.Value;
                profile.DeferEmbedding(now + options.Value.EmbeddingRetryDelay);
                await publisher.PublishAsync(new GuestProfileRefreshDue(profile.TenantId, profile.GuestId, dueAt)).ConfigureAwait(false);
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "The profile embedding timer failed; retrying at the next interval")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
