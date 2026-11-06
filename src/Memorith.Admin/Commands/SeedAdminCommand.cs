using Memorith.Admin.Identity;
using Microsoft.AspNetCore.Identity;

namespace Memorith.Admin.Commands;

/// <summary>
/// <c>seed-admin --user &lt;name&gt; [--role &lt;role&gt;]... [--email &lt;email&gt;] [--password-stdin]</c>: creates a
/// staff account (default role: Admin) after applying the admin identity migrations. The password is never a
/// command-line argument (it would end up in shell history and process lists). It is read, in this order, from:
/// stdin's first line with <c>--password-stdin</c>; the <c>MEMORITH_ADMIN_PASSWORD</c> environment variable;
/// a masked prompt (asked twice) when the terminal is interactive. If the user already exists nothing is changed
/// and the exit code is 0, so the command is safe to repeat in scripts. Exit codes: 0 created or already there,
/// 1 failure (e.g. password rejected by the policy), 2 usage error.
/// </summary>
internal static partial class SeedAdminCommand
{
    public const string Name = "seed-admin";
    public const string PasswordEnvironmentVariable = "MEMORITH_ADMIN_PASSWORD";

    private const string Usage =
        "Usage: seed-admin --user <name> [--role <Viewer|Editor|PrivacyOfficer|Admin>]... [--email <email>] [--password-stdin]\n" +
        $"Password: --password-stdin (first line of stdin), else ${PasswordEnvironmentVariable}, else an interactive prompt.";

    public static async Task<int> RunAsync(IHost host, string[] args, CommandConsole console)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(console);
        using (host)
        {
            return await RunAsync(host.Services, args, console).ConfigureAwait(false);
        }
    }

    public static async Task<int> RunAsync(IServiceProvider services, string[] args, CommandConsole console)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(console);
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("Memorith.Admin.SeedAdmin");

        if (!TryParse(args, out var options, out var error))
        {
            await console.Error.WriteLineAsync(error).ConfigureAwait(false);
            await console.Error.WriteLineAsync(Usage).ConfigureAwait(false);
            return 2;
        }

        var password = await ReadPasswordAsync(options.PasswordFromStdin, console).ConfigureAwait(false);
        if (password.Error is not null)
        {
            await console.Error.WriteLineAsync(password.Error).ConfigureAwait(false);
            return password.ExitCode;
        }

        try
        {
            await AdminIdentityMigrator.MigrateAsync(services).ConfigureAwait(false);
            var result = await SeedAsync(services, options.User, password.Value!, options.Roles, options.Email).ConfigureAwait(false);
            switch (result.Outcome)
            {
                case SeedOutcome.Created:
                    LogCreated(logger, options.User, string.Join(", ", options.Roles));
                    await console.Out.WriteLineAsync($"Created '{options.User}' with roles: {string.Join(", ", options.Roles)}.").ConfigureAwait(false);
                    return 0;
                case SeedOutcome.AlreadyExists:
                    LogExists(logger, options.User);
                    await console.Out.WriteLineAsync($"'{options.User}' already exists; nothing changed (the password was not updated).").ConfigureAwait(false);
                    return 0;
                default:
                    await console.Error.WriteLineAsync($"Could not create '{options.User}': {string.Join(" ", result.Errors)}").ConfigureAwait(false);
                    return 1;
            }
        }
#pragma warning disable CA1031 // Any failure must become a non-zero exit code.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogFailed(logger, ex);
            await console.Error.WriteLineAsync($"seed-admin failed: {ex.Message}").ConfigureAwait(false);
            return 1;
        }
    }

    /// <summary>Creates <paramref name="userName"/> with <paramref name="roles"/> unless the user exists.</summary>
    public static async Task<SeedResult> SeedAsync(
        IServiceProvider services, string userName, string password, IReadOnlyList<string> roles, string? email = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        await using var scope = services.CreateAsyncScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<AdminUser>>();

        if (await userManager.FindByNameAsync(userName).ConfigureAwait(false) is not null)
        {
            return new SeedResult(SeedOutcome.AlreadyExists, []);
        }

        var user = new AdminUser(userName) { Email = email };
        var created = await userManager.CreateAsync(user, password).ConfigureAwait(false);
        if (!created.Succeeded)
        {
            return new SeedResult(SeedOutcome.Failed, created.Errors.Select(e => e.Description).ToList());
        }

        var added = await userManager.AddToRolesAsync(user, roles).ConfigureAwait(false);
        if (!added.Succeeded)
        {
            await userManager.DeleteAsync(user).ConfigureAwait(false);
            return new SeedResult(SeedOutcome.Failed, added.Errors.Select(e => e.Description).ToList());
        }

        return new SeedResult(SeedOutcome.Created, []);
    }

    /// <summary>The optional first admin of the <c>migrate</c> command (<c>Admin:Seed:User</c> + the password variable).</summary>
    public static async Task SeedFromConfigurationAsync(IServiceProvider services, IConfiguration configuration, CommandConsole console, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(console);
        var userName = configuration["Admin:Seed:User"];
        var password = console.GetEnvironmentVariable(PasswordEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(userName) || string.IsNullOrEmpty(password))
        {
            return;
        }

        var result = await SeedAsync(services, userName, password, [AdminRoles.Admin]).ConfigureAwait(false);
        switch (result.Outcome)
        {
            case SeedOutcome.Created:
                LogCreated(logger, userName, AdminRoles.Admin);
                break;
            case SeedOutcome.AlreadyExists:
                LogExists(logger, userName);
                break;
            default:
                throw new InvalidOperationException($"Could not create the first admin '{userName}': {string.Join(" ", result.Errors)}");
        }
    }

    internal static bool TryParse(string[] args, out SeedAdminOptions options, out string error)
    {
        string? user = null;
        string? email = null;
        var fromStdin = false;
        var roles = new List<string>();
        options = new SeedAdminOptions(string.Empty, [], null, false);
        error = string.Empty;

        for (var i = 1; i < args.Length; i++)
        {
            var value = i + 1 < args.Length ? args[i + 1] : null;
            switch (args[i])
            {
                case "--user" when value is not null:
                    user = value;
                    i++;
                    break;
                case "--email" when value is not null:
                    email = value;
                    i++;
                    break;
                case "--role" when value is not null:
                    if (AdminRoles.Normalize(value) is not { } role)
                    {
                        error = $"Unknown role '{value}'.";
                        return false;
                    }

                    roles.Add(role);
                    i++;
                    break;
                case "--password-stdin":
                    fromStdin = true;
                    break;
                case "--password":
                    error = $"Passwords are not accepted on the command line; use --password-stdin, ${PasswordEnvironmentVariable} or the prompt.";
                    return false;
                default:
                    error = $"Unexpected argument '{args[i]}'.";
                    return false;
            }
        }

        if (string.IsNullOrWhiteSpace(user))
        {
            error = "--user is required.";
            return false;
        }

        if (roles.Count == 0)
        {
            roles.Add(AdminRoles.Admin);
        }

        options = new SeedAdminOptions(user, roles.Distinct(StringComparer.Ordinal).ToList(), email, fromStdin);
        return true;
    }

    private static async Task<(string? Value, string? Error, int ExitCode)> ReadPasswordAsync(bool fromStdin, CommandConsole console)
    {
        if (fromStdin)
        {
            var line = await console.In.ReadLineAsync().ConfigureAwait(false);
            return string.IsNullOrEmpty(line)
                ? (null, "--password-stdin was given but stdin is empty.", 2)
                : (line, null, 0);
        }

        var fromEnvironment = console.GetEnvironmentVariable(PasswordEnvironmentVariable);
        if (!string.IsNullOrEmpty(fromEnvironment))
        {
            return (fromEnvironment, null, 0);
        }

        if (!console.IsInteractive)
        {
            return (null, $"No password: use --password-stdin or set {PasswordEnvironmentVariable} when not running interactively.", 2);
        }

        var first = console.ReadSecret("Password: ");
        var second = console.ReadSecret("Repeat password: ");
        if (string.IsNullOrEmpty(first))
        {
            return (null, "The password is empty.", 2);
        }

        return first == second ? (first, null, 0) : (null, "The passwords do not match.", 2);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Created admin user {UserName} with roles {Roles}")]
    private static partial void LogCreated(ILogger logger, string userName, string roles);

    [LoggerMessage(Level = LogLevel.Information, Message = "Admin user {UserName} already exists; nothing changed")]
    private static partial void LogExists(ILogger logger, string userName);

    [LoggerMessage(Level = LogLevel.Error, Message = "seed-admin failed")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}

internal sealed record SeedAdminOptions(string User, IReadOnlyList<string> Roles, string? Email, bool PasswordFromStdin);

internal enum SeedOutcome
{
    Created,
    AlreadyExists,
    Failed,
}

internal sealed record SeedResult(SeedOutcome Outcome, IReadOnlyList<string> Errors);
