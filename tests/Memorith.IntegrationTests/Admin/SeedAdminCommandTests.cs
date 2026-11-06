using Memorith.Admin.Commands;
using Memorith.Admin.Identity;
using Memorith.IntegrationTests.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace Memorith.IntegrationTests.Admin;

public sealed class SeedAdminCommandTests(PostgresFixture postgres) : IAsyncLifetime
{
    private const string Password = "Seed-Password-123";
    private AdminTestHost _host = default!;

    public async ValueTask InitializeAsync() => _host = await AdminTestHost.StartAsync(postgres);

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task Password_from_stdin_creates_the_user_with_its_roles_and_a_repeat_changes_nothing()
    {
        var console = Console(stdin: Password + "\n");

        var exit = await SeedAdminCommand.RunAsync(_host.Services, ["seed-admin", "--user", "first", "--role", "Admin", "--role", "editor", "--password-stdin"], console);

        exit.ShouldBe(0, console.Error.ToString());
        await using (var scope = _host.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<AdminUser>>();
            var user = (await users.FindByNameAsync("first")).ShouldNotBeNull();
            (await users.CheckPasswordAsync(user, Password)).ShouldBeTrue();
            (await users.GetRolesAsync(user)).ShouldBe([AdminRoles.Admin, AdminRoles.Editor], ignoreOrder: true);
        }

        var again = Console(stdin: "Another-Password-456\n");
        (await SeedAdminCommand.RunAsync(_host.Services, ["seed-admin", "--user", "first", "--password-stdin"], again)).ShouldBe(0);
        again.Out.ToString()!.ShouldContain("already exists");
        await using (var scope = _host.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<AdminUser>>();
            (await users.CheckPasswordAsync((await users.FindByNameAsync("first"))!, Password)).ShouldBeTrue();
        }
    }

    [Fact]
    public async Task Password_from_the_environment_variable_is_used_when_stdin_is_not_requested()
    {
        var console = Console(environment: new() { [SeedAdminCommand.PasswordEnvironmentVariable] = Password });

        (await SeedAdminCommand.RunAsync(_host.Services, ["seed-admin", "--user", "from-env"], console)).ShouldBe(0);

        await using var scope = _host.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AdminUser>>();
        var user = (await users.FindByNameAsync("from-env")).ShouldNotBeNull();
        (await users.GetRolesAsync(user)).ShouldBe([AdminRoles.Admin]);
    }

    [Fact]
    public async Task Interactive_prompt_must_match()
    {
        var answers = new Queue<string>([Password, "Different-Password-1"]);
        var console = Console(interactive: true, readSecret: _ => answers.Dequeue());

        (await SeedAdminCommand.RunAsync(_host.Services, ["seed-admin", "--user", "typo"], console)).ShouldBe(2);
        console.Error.ToString()!.ShouldContain("do not match");
    }

    [Fact]
    public async Task Without_a_password_source_a_non_interactive_run_fails_with_a_usage_error()
    {
        var console = Console();

        (await SeedAdminCommand.RunAsync(_host.Services, ["seed-admin", "--user", "nobody"], console)).ShouldBe(2);
        console.Error.ToString()!.ShouldContain(SeedAdminCommand.PasswordEnvironmentVariable);
    }

    [Fact]
    public async Task Password_that_breaks_the_policy_fails_and_creates_nothing()
    {
        var console = Console(stdin: "short\n");

        (await SeedAdminCommand.RunAsync(_host.Services, ["seed-admin", "--user", "weak", "--password-stdin"], console)).ShouldBe(1);

        await using var scope = _host.Services.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<UserManager<AdminUser>>().FindByNameAsync("weak")).ShouldBeNull();
    }

    [Fact]
    public async Task Migrate_command_seeds_the_configured_first_admin_once()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Admin:Seed:User"] = "apphost-admin" })
            .Build();
        var console = Console(environment: new() { [SeedAdminCommand.PasswordEnvironmentVariable] = Password });

        await SeedAdminCommand.SeedFromConfigurationAsync(_host.Services, configuration, console, NullLogger.Instance);
        await SeedAdminCommand.SeedFromConfigurationAsync(_host.Services, configuration, console, NullLogger.Instance);

        await using var scope = _host.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AdminUser>>();
        var user = (await users.FindByNameAsync("apphost-admin")).ShouldNotBeNull();
        (await users.IsInRoleAsync(user, AdminRoles.Admin)).ShouldBeTrue();
    }

    private static CommandConsole Console(
        string stdin = "",
        Dictionary<string, string>? environment = null,
        bool interactive = false,
        Func<string, string?>? readSecret = null) =>
        new(
            new StringReader(stdin),
            new StringWriter(),
            new StringWriter(),
            interactive,
            name => environment is not null && environment.TryGetValue(name, out var value) ? value : null,
            readSecret ?? (_ => throw new InvalidOperationException("No prompt expected")));
}
