using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Memorith.Infrastructure.RecommendationData;

/// <summary>
/// The scheduled part of the RecommendationJobs worker role: runs <see cref="RecommendationDataJobs.RunAllAsync"/>
/// at start (when <see cref="RecommendationJobsOptions.RunOnStart"/>) and then every
/// <see cref="RecommendationJobsOptions.Interval"/>. A failed run is logged and retried at the next tick; a tenant
/// being computed by another process is skipped. Registered only when <c>Recommendation:Jobs:Enabled</c> is true.
/// </summary>
internal sealed partial class RecommendationDataService(
    RecommendationDataJobs jobs,
    IOptions<RecommendationJobsOptions> options,
    TimeProvider timeProvider,
    ILogger<RecommendationDataService> logger) : BackgroundService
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
                await jobs.RunAllAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // A failed run (database down) must not stop the host; the next tick retries.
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

    [LoggerMessage(Level = LogLevel.Error, Message = "Recommendation-data run failed; retrying at the next interval")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
