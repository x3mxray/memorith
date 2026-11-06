using System.Security.Claims;
using Memorith.Admin.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Memorith.Admin.Tests;

public class AdminPolicyTests
{
    private static readonly IAuthorizationService Authorization = new ServiceCollection()
        .AddLogging()
        .AddAuthorization(AdminPolicies.Configure)
        .BuildServiceProvider()
        .GetRequiredService<IAuthorizationService>();

    public static TheoryData<string, string, bool> Matrix => new()
    {
        // role, policy, allowed
        { AdminRoles.Viewer, AdminPolicies.CanView, true },
        { AdminRoles.Viewer, AdminPolicies.CanEdit, false },
        { AdminRoles.Viewer, AdminPolicies.CanErase, false },
        { AdminRoles.Viewer, AdminPolicies.CanAdminister, false },
        { AdminRoles.Editor, AdminPolicies.CanView, true },
        { AdminRoles.Editor, AdminPolicies.CanEdit, true },
        { AdminRoles.Editor, AdminPolicies.CanErase, false },
        { AdminRoles.Editor, AdminPolicies.CanAdminister, false },
        { AdminRoles.PrivacyOfficer, AdminPolicies.CanView, true },
        { AdminRoles.PrivacyOfficer, AdminPolicies.CanEdit, false },
        { AdminRoles.PrivacyOfficer, AdminPolicies.CanErase, true },
        { AdminRoles.PrivacyOfficer, AdminPolicies.CanAdminister, false },
        { AdminRoles.Admin, AdminPolicies.CanView, true },
        { AdminRoles.Admin, AdminPolicies.CanEdit, false },
        { AdminRoles.Admin, AdminPolicies.CanErase, false },
        { AdminRoles.Admin, AdminPolicies.CanAdminister, true },
    };

    [Theory]
    [MemberData(nameof(Matrix))]
    public async Task Each_role_gets_exactly_its_policies(string role, string policy, bool allowed)
    {
        var result = await Authorization.AuthorizeAsync(SignedIn(role), policy);

        result.Succeeded.ShouldBe(allowed);
    }

    [Fact]
    public async Task Roles_combine()
    {
        var user = SignedIn(AdminRoles.Admin, AdminRoles.Editor);

        (await Authorization.AuthorizeAsync(user, AdminPolicies.CanAdminister)).Succeeded.ShouldBeTrue();
        (await Authorization.AuthorizeAsync(user, AdminPolicies.CanEdit)).Succeeded.ShouldBeTrue();
        (await Authorization.AuthorizeAsync(user, AdminPolicies.CanErase)).Succeeded.ShouldBeFalse();
    }

    [Theory]
    [InlineData(AdminPolicies.CanView)]
    [InlineData(AdminPolicies.CanEdit)]
    [InlineData(AdminPolicies.CanErase)]
    [InlineData(AdminPolicies.CanAdminister)]
    public async Task Anonymous_and_roleless_users_are_denied_everything(string policy)
    {
        (await Authorization.AuthorizeAsync(new ClaimsPrincipal(new ClaimsIdentity()), policy)).Succeeded.ShouldBeFalse();
        (await Authorization.AuthorizeAsync(SignedIn(), policy)).Succeeded.ShouldBeFalse();
    }

    [Fact]
    public async Task Fallback_policy_requires_a_signed_in_staff_role()
    {
        var options = new AuthorizationOptions();
        AdminPolicies.Configure(options);

        options.FallbackPolicy.ShouldNotBeNull();
        (await Authorization.AuthorizeAsync(SignedIn(AdminRoles.Viewer), options.FallbackPolicy)).Succeeded.ShouldBeTrue();
        (await Authorization.AuthorizeAsync(SignedIn(), options.FallbackPolicy)).Succeeded.ShouldBeFalse();
        (await Authorization.AuthorizeAsync(new ClaimsPrincipal(new ClaimsIdentity()), options.FallbackPolicy)).Succeeded.ShouldBeFalse();
    }

    private static ClaimsPrincipal SignedIn(params string[] roles) =>
        new(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, "staff"), .. roles.Select(r => new Claim(ClaimTypes.Role, r))],
            authenticationType: "Test"));
}
