using Memorith.Admin.Identity;

namespace Memorith.Admin.Commands;

/// <summary>
/// <c>Memorith.Admin migrate</c>: applies the admin identity migrations (schema <c>admin_identity</c>), then exits.
/// The AppHost runs it as the <c>admin-migrator</c> resource after <c>Memorith.Workers migrate</c>, because the workers
/// must not reference the admin identity store. When <c>Admin:Seed:User</c> and <c>MEMORITH_ADMIN_PASSWORD</c> are
/// both set it also creates that Admin account if it does not exist (the AppHost's <c>admin-password</c> parameter).
/// </summary>
internal static partial class MigrateCommand
{
    public const string Name = "migrate";

    public static async Task<int> RunAsync(IHost host, CommandConsole console)
    {
        ArgumentNullException.ThrowIfNull(host);
        using (host)
        {
            var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Memorith.Admin.Migrate");
            var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
            try
            {
                LogStarting(logger);
                await AdminIdentityMigrator.MigrateAsync(host.Services, lifetime.ApplicationStopping).ConfigureAwait(false);
                await SeedAdminCommand.SeedFromConfigurationAsync(
                    host.Services, host.Services.GetRequiredService<IConfiguration>(), console, logger).ConfigureAwait(false);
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

    [LoggerMessage(Level = LogLevel.Information, Message = "Applying admin identity migrations")]
    private static partial void LogStarting(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Admin identity migrations applied")]
    private static partial void LogCompleted(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "Admin identity migration failed")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
