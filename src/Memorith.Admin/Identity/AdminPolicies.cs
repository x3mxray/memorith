using Microsoft.AspNetCore.Authorization;

namespace Memorith.Admin.Identity;

/// <summary>
/// Authorization policies of Memorith Admin, named by what they allow. Roles do not imply each other, except that
/// every staff role can view (masked) guest data: an Admin manages users and settings but sees unmasked PII only
/// if they also hold Editor, and only a PrivacyOfficer can erase or export.
/// </summary>
public static class AdminPolicies
{
    /// <summary>Any staff role: browse guests and facts (PII masked unless <see cref="CanEdit"/>). Also the fallback policy.</summary>
    public const string CanView = "CanView";

    /// <summary>Editor: unmasked view, add/delete facts, playgrounds, personas.</summary>
    public const string CanEdit = "CanEdit";

    /// <summary>PrivacyOfficer: erasure and data export.</summary>
    public const string CanErase = "CanErase";

    /// <summary>Admin: admin users, tenants, settings.</summary>
    public const string CanAdminister = "CanAdminister";

    public static void Configure(AuthorizationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var canView = new AuthorizationPolicyBuilder()
            .RequireAuthenticatedUser()
            .RequireRole(AdminRoles.All)
            .Build();

        options.AddPolicy(CanView, canView);
        options.AddPolicy(CanEdit, policy => policy.RequireAuthenticatedUser().RequireRole(AdminRoles.Editor));
        options.AddPolicy(CanErase, policy => policy.RequireAuthenticatedUser().RequireRole(AdminRoles.PrivacyOfficer));
        options.AddPolicy(CanAdminister, policy => policy.RequireAuthenticatedUser().RequireRole(AdminRoles.Admin));

        // Every page and endpoint needs a signed-in staff member unless it opts out with [AllowAnonymous]
        // (login, two-factor sign-in, access denied, health, static assets).
        options.FallbackPolicy = canView;
    }
}
