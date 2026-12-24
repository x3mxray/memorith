using Memorith.Infrastructure.Insights;

namespace Memorith.Workers;

/// <summary>
/// <c>backfill-insights [--tenant &lt;name&gt;]</c>: records the segment memberships (<c>trait_membership</c>, T4d.9) of every
/// active guest of the named tenant, or of every tenant, once; prints the counts and exits. For memory that predates the
/// Insights recorder or a change of the pack's trait map. Running it again changes nothing.
/// </summary>
internal static partial class BackfillInsightsCommand
{
    public const string Name = "backfill-insights";

    public static async Task<int> RunAsync(IHost host, string[] args)
    {
        using (host)
        {
            if (!ComputeRecoDataCommand.TryParse(args, out var tenant, out var error))
            {
                await Console.Error.WriteLineAsync(error).ConfigureAwait(false);
                await Console.Error.WriteLineAsync($"Usage: {Name} [--tenant <name>]").ConfigureAwait(false);
                return 2;
            }

            var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Memorith.Workers.BackfillInsights");
            try
            {
                // The host is not started: no messaging and no hosted services are needed for a one-shot run.
                var results = await host.Services.GetRequiredService<TraitMembershipBackfill>().RunAsync(tenant).ConfigureAwait(false);
                foreach (var result in results)
                {
                    await Console.Out.WriteLineAsync(
                        $"tenant {result.TenantId}: {result.Guests} guests, {result.Recorded} with new or ended memberships, {result.Unchanged} unchanged").ConfigureAwait(false);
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

    [LoggerMessage(Level = LogLevel.Error, Message = "Backfilling the Insights memberships of '{Tenant}' failed")]
    private static partial void LogFailed(ILogger logger, Exception exception, string tenant);
}
