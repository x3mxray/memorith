using System.Diagnostics;
using Memorith.Core.Memory;
using Memorith.Core.Messages;
using Memorith.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Memorith.Infrastructure.Memory;

/// <summary>
/// Moves due facts (status <c>active</c>, <c>expires_at &lt;= now</c>) to <see cref="FactStatus.Expired"/>,
/// across all tenants: once at start, then every <see cref="FactExpiryOptions.Interval"/>. Each batch is one
/// transaction holding the fact changes, one <c>fact_audit</c> row per fact and one <c>MemoryChanged</c>
/// (<see cref="MemoryChangeSource.Expiry"/>) per guest in the outbox. Batches lock their rows with
/// <c>FOR UPDATE SKIP LOCKED</c>, so several pods split the work instead of expiring a fact twice, and a fact
/// locked by a running write cycle is simply picked up by the next run.
/// </summary>
/// <remarks>Needs messaging (the outbox) as well as persistence.</remarks>
internal sealed partial class FactExpiryService(
    IServiceScopeFactory scopeFactory,
    IOptions<FactExpiryOptions> options,
    TimeProvider timeProvider,
    MemoryTelemetry telemetry,
    ILogger<FactExpiryService> logger) : BackgroundService
{
    /// <summary>Expires every fact due at or before now and returns how many were expired.</summary>
    public async Task<int> ExpireDueAsync(CancellationToken cancellationToken)
    {
        using var activity = MemoryTelemetry.ActivitySource.StartActivity("memory.facts.expire");
        var batchSize = Math.Max(1, options.Value.BatchSize);
        var now = timeProvider.GetUtcNow().ToUniversalTime();
        var total = 0;
        try
        {
            int expired;
            do
            {
                expired = await ExpireBatchAsync(now, batchSize, cancellationToken).ConfigureAwait(false);
                total += expired;
            }
            while (expired == batchSize && !cancellationToken.IsCancellationRequested);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw;
        }
        finally
        {
            telemetry.FactsExpired.Add(total);
            activity?.SetTag("memorith.memory.facts_expired", total);
        }

        return total;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = options.Value.Interval;
        if (interval <= TimeSpan.Zero)
        {
            interval = TimeSpan.FromMinutes(1);
        }

        using var timer = new PeriodicTimer(interval, timeProvider);
        do
        {
            try
            {
                var expired = await ExpireDueAsync(stoppingToken).ConfigureAwait(false);
                LogExpired(logger, expired);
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

    private async Task<int> ExpireBatchAsync(DateTimeOffset now, int batchSize, CancellationToken cancellationToken)
    {
        // A system job: no tenant in scope, so the tenant filter is ignored explicitly. Every row still keeps
        // its own tenant_id, and the audit row copies it from the fact.
        await using var outer = scopeFactory.CreateAsyncScope();
        var strategy = outer.ServiceProvider.GetRequiredService<MemorithDbContext>().Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async ct =>
        {
            // A fresh scope per attempt: a fresh context and outbox (the API-style retrying strategy may re-run this).
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
            var publisher = scope.ServiceProvider.GetRequiredService<IMessagePublisher>();
            var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

            var due = await db.MemoryFacts
                .FromSql($"""
                    SELECT * FROM memory_fact
                    WHERE status = 'active' AND expires_at IS NOT NULL AND expires_at <= {now}
                    ORDER BY expires_at
                    LIMIT {batchSize}
                    FOR UPDATE SKIP LOCKED
                    """)
                .IgnoreQueryFilters([MemorithDbContext.TenantFilter])
                .AsTracking()
                .ToListAsync(ct)
                .ConfigureAwait(false);

            foreach (var fact in due)
            {
                var before = fact.ToSnapshotJson();
                fact.Expire(now);
                db.FactAudits.Add(FactAudit.For(fact, FactAuditAction.Expire, before, FactActors.FactExpiry, [], now));
            }

            // One MemoryChanged per guest, in the same transaction (outbox), so the profile drops expired intents.
            foreach (var guest in due.GroupBy(f => (f.TenantId, f.GuestId)))
            {
                await publisher.PublishAsync(new MemoryChanged(
                    guest.Key.TenantId, guest.Key.GuestId, MemoryChangeSource.Expiry, [.. guest.Select(f => f.Id)], now)).ConfigureAwait(false);
            }

            await unitOfWork.CommitAsync(ct).ConfigureAwait(false);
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

    [LoggerMessage(Level = LogLevel.Debug, Message = "Expired {Count} due facts")]
    private static partial void LogExpired(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Fact expiry failed; retrying at the next interval")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
