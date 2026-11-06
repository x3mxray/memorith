using System.Security.Claims;
using Memorith.Admin.Commands;
using Memorith.Admin.Identity;
using Shouldly;

namespace Memorith.Admin.Tests;

public class AdminIdentityUnitTests
{
    [Fact]
    public void Sso_roles_map_through_the_table_and_by_role_name()
    {
        var options = new AdminSsoOptions { RoleClaimType = "groups" };
        options.RoleMappings["memorith-editors"] = "Editor";
        options.RoleMappings["dpo"] = "privacyofficer";
        var principal = Principal(
            ("groups", "memorith-editors"),
            ("groups", "dpo"),
            ("groups", "viewer"),
            ("groups", "unrelated"),
            ("roles", "Admin")); // wrong claim type: ignored

        SsoRoleMapper.Map(principal, options)
            .ShouldBe([AdminRoles.Editor, AdminRoles.PrivacyOfficer, AdminRoles.Viewer], ignoreOrder: true);
    }

    [Fact]
    public void Sso_role_claim_holding_a_json_array_is_split()
    {
        var options = new AdminSsoOptions();

        SsoRoleMapper.Map(Principal(("roles", """["Admin","Viewer"]""")), options)
            .ShouldBe([AdminRoles.Admin, AdminRoles.Viewer], ignoreOrder: true);
    }

    [Fact]
    public void Sso_user_without_a_mapped_claim_gets_no_role()
    {
        SsoRoleMapper.Map(Principal(("roles", "everyone")), new AdminSsoOptions()).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("/", true)]
    [InlineData("/admin/users?x=1", true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("https://evil.example/", false)]
    [InlineData("//evil.example/", false)]
    [InlineData("/\\evil.example/", false)]
    [InlineData("admin/users", false)]
    public void Only_local_return_urls_are_kept(string? url, bool local)
    {
        LocalUrl.IsLocal(url).ShouldBe(local);
        LocalUrl.OrHome(url).ShouldBe(local ? url : "/");
    }

    [Fact]
    public void Seed_admin_parses_user_roles_and_stdin_flag()
    {
        SeedAdminCommand.TryParse(
            ["seed-admin", "--user", "alice", "--role", "editor", "--role", "Admin", "--password-stdin"],
            out var options,
            out _).ShouldBeTrue();

        options.User.ShouldBe("alice");
        options.Roles.ShouldBe([AdminRoles.Editor, AdminRoles.Admin]);
        options.PasswordFromStdin.ShouldBeTrue();
    }

    [Fact]
    public void Seed_admin_defaults_to_the_admin_role()
    {
        SeedAdminCommand.TryParse(["seed-admin", "--user", "root"], out var options, out _).ShouldBeTrue();

        options.Roles.ShouldBe([AdminRoles.Admin]);
        options.PasswordFromStdin.ShouldBeFalse();
    }

    [Theory]
    [InlineData("seed-admin")]
    [InlineData("seed-admin --role Admin")]
    [InlineData("seed-admin --user alice --role Superuser")]
    [InlineData("seed-admin --user alice --password secret")]
    [InlineData("seed-admin --user alice --unknown")]
    public void Seed_admin_rejects_bad_arguments_and_passwords_on_the_command_line(string commandLine)
    {
        SeedAdminCommand.TryParse(commandLine.Split(' '), out _, out var error).ShouldBeFalse();
        error.ShouldNotBeNullOrWhiteSpace();
    }

    private static ClaimsPrincipal Principal(params (string Type, string Value)[] claims) =>
        new(new ClaimsIdentity(claims.Select(c => new Claim(c.Type, c.Value)), "oidc"));
}
