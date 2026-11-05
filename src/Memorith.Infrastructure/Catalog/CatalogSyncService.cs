using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Memorith.Infrastructure.Catalog;

/// <summary>
/// The scheduled part of the CatalogSync worker role: runs <see cref="CatalogSync"/> for
/// <c>Catalog:Sync:Tenant</c> at start (when <see cref="CatalogSyncOptions.RunOnStart"/>) and then every
/// <see cref="CatalogSyncOptions.Interval"/>. A failed run is logged and retried at the next tick; a run that finds
/// another sync of the same tenant in progress skips. Registered only when <c>Catalog:Sync:Enabled</c> is true.
/// </summary>
internal sealed partial class CatalogSyncService(
    CatalogSync sync,
    IOptions<CatalogSyncOptions> options,
    TimeProvider timeProvider,
    ILogger<CatalogSyncService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        using var timer = new PeriodicTimer(settings.Interval, timeProvider);
        if (!settings.RunOnStart && !await WaitAsync(timer, stoppingToken).ConfigureAwait(false))
        {
            return;
        }

        do
        {
            try
            {
                await sync.SyncAsync(settings.Tenant!, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // A failed run (source folder missing, database down) must not stop the host; the next tick retries.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogFailed(logger, ex, settings.Tenant);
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

    [LoggerMessage(Level = LogLevel.Error, Message = "Catalog sync for tenant '{Tenant}' failed; retrying at the next interval")]
    private static partial void LogFailed(ILogger logger, Exception exception, string? tenant);
}
