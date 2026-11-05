using Memorith.Infrastructure.RecommendationData;

namespace Memorith.Workers;

/// <summary>
/// <c>compute-reco-data [--tenant &lt;name&gt;]</c>: computes <c>co_purchase</c> and <c>popular_items</c> once (for the
/// named tenant, or for <c>Recommendation:Jobs:Tenants</c> / every tenant without <c>--tenant</c>) with the
/// <c>Recommendation:Jobs</c> configuration, prints the counts and exits. The on-demand counterpart of the scheduled
/// RecommendationJobs role. A tenant already being computed elsewhere is skipped and reported.
/// </summary>
internal static partial class ComputeRecoDataCommand
{
    public const string Name = "compute-reco-data";

    public static async Task<int> RunAsync(IHost host, string[] args)
    {
        using (host)
        {
            if (!TryParse(args, out var tenant, out var error))
            {
                await Console.Error.WriteLineAsync(error).ConfigureAwait(false);
                await Console.Error.WriteLineAsync($"Usage: {Name} [--tenant <name>]").ConfigureAwait(false);
                return 2;
            }

            var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Memorith.Workers.ComputeRecoData");
            try
            {
                // The host is not started: no messaging and no hosted services are needed for a one-shot run.
                var jobs = host.Services.GetRequiredService<RecommendationDataJobs>();
                var results = tenant is null
                    ? await jobs.RunAllAsync().ConfigureAwait(false)
                    : [await jobs.RunAsync(tenant).ConfigureAwait(false)];
                foreach (var result in results)
                {
                    await Console.Out.WriteLineAsync(result.Skipped
                        ? $"tenant {result.TenantId}: already being computed elsewhere; nothing done."
                        : $"tenant {result.TenantId}: co_purchase rows: {result.CoPurchaseRows}, popular_items lists: {result.PopularScopes}").ConfigureAwait(false);
                }

                return 0;
            }
#pragma warning disable CA1031 // Any failure must become a non-zero exit code.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogFailed(logger, ex, tenant ?? "(all)");
                return 1;
            }
        }
    }

    internal static bool TryParse(string[] args, out string? tenant, out string error)
    {
        tenant = null;
        error = string.Empty;
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] == "--tenant" && i + 1 < args.Length && !string.IsNullOrWhiteSpace(args[i + 1]))
            {
                tenant = args[++i];
                continue;
            }

            error = $"Unexpected argument '{args[i]}'.";
            return false;
        }

        return true;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Computing recommendation data for '{Tenant}' failed")]
    private static partial void LogFailed(ILogger logger, Exception exception, string tenant);
}
