using Memorith.Infrastructure.Persistence;

namespace Memorith.Workers;

/// <summary>The <c>migrate</c> command: applies EF Core migrations and reports success as the exit code.</summary>
internal static partial class MigrationCommand
{
    public static async Task<int> RunAsync(IHost host)
    {
        using (host)
        {
            var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Memorith.Workers.Migrate");
            var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
            try
            {
                LogStarting(logger);
                await MemorithDatabaseMigrator.MigrateAsync(host.Services, lifetime.ApplicationStopping).ConfigureAwait(false);
                LogCompleted(logger);
                return 0;
            }
#pragma warning disable CA1031 // Any failure must become a non-zero exit code for the orchestrator.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogFailed(logger, ex);
                return 1;
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Applying database migrations")]
    private static partial void LogStarting(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Database migrations applied")]
    private static partial void LogCompleted(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "Database migration failed")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
