using Memorith.Infrastructure.Catalog;

namespace Memorith.Workers;

/// <summary>
/// <c>sync-catalog --tenant &lt;name&gt;</c>: runs one full catalog sync (upsert, missing-product policy, embeddings)
/// for the named tenant with the <c>Catalog</c> configuration, prints the counts and exits. The on-demand
/// counterpart of the scheduled CatalogSync role. If a sync of that tenant is already running elsewhere, it
/// does nothing and says so.
/// </summary>
internal static partial class SyncCatalogCommand
{
    public const string Name = "sync-catalog";

    public static async Task<int> RunAsync(IHost host, string[] args)
    {
        using (host)
        {
            if (!TryParse(args, out var tenant, out var error))
            {
                await Console.Error.WriteLineAsync(error).ConfigureAwait(false);
                await Console.Error.WriteLineAsync($"Usage: {Name} --tenant <name>").ConfigureAwait(false);
                return 2;
            }

            var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Memorith.Workers.SyncCatalog");
            var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
            try
            {
                // Started so Wolverine can deliver the outbox messages after each commit.
                await host.StartAsync(lifetime.ApplicationStopping).ConfigureAwait(false);
                var result = await host.Services.GetRequiredService<CatalogSync>().SyncAsync(tenant, lifetime.ApplicationStopping).ConfigureAwait(false);
                await Console.Out.WriteLineAsync(result.Skipped
                    ? $"A catalog sync of tenant '{tenant}' is already running; nothing done."
                    : $"created: {result.Created}, updated: {result.Updated}, unchanged: {result.Unchanged}, failed: {result.Failed}, " +
                      $"removed: {result.Removed}, embedded: {result.Embedded}, left to embed: {result.EmbeddingDeferred}").ConfigureAwait(false);
                await host.StopAsync(CancellationToken.None).ConfigureAwait(false);
                return 0;
            }
#pragma warning disable CA1031 // Any failure must become a non-zero exit code.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogFailed(logger, ex, tenant);
                return 1;
            }
        }
    }

    internal static bool TryParse(string[] args, out string tenant, out string error)
    {
        tenant = error = string.Empty;
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] == "--tenant" && i + 1 < args.Length)
            {
                tenant = args[++i];
                continue;
            }

            error = $"Unexpected argument '{args[i]}'.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(tenant))
        {
            error = "--tenant is required.";
            return false;
        }

        return true;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Catalog sync of tenant '{Tenant}' failed")]
    private static partial void LogFailed(ILogger logger, Exception exception, string tenant);
}
