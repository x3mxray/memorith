namespace Memorith.Admin.Identity;

/// <summary>
/// Optional company sign-in through OpenID Connect (<c>Admin:Sso</c>, ADR-0013). Local accounts stay enabled for
/// break-glass access. Roles come only from <see cref="RoleClaimType"/> claims, mapped through
/// <see cref="RoleMappings"/>; a user with no mapped role is refused.
/// </summary>
public sealed class AdminSsoOptions
{
    public const string SectionName = "Admin:Sso";

    /// <summary>The authentication scheme name of the OpenID Connect handler.</summary>
    public const string Scheme = "oidc";

    public bool Enabled { get; set; }

    /// <summary>Button text on the login page.</summary>
    public string DisplayName { get; set; } = "Company sign-in";

    /// <summary>The issuer, e.g. <c>https://login.microsoftonline.com/{tenant}/v2.0</c> or a Keycloak realm URL.</summary>
    public string? Authority { get; set; }

    public string? ClientId { get; set; }

    /// <summary>A secret: set it through user-secrets or the environment (<c>Admin__Sso__ClientSecret</c>), never appsettings.</summary>
    public string? ClientSecret { get; set; }

    public string CallbackPath { get; set; } = "/signin-oidc";

    public string SignedOutCallbackPath { get; set; } = "/signout-callback-oidc";

    /// <summary>Scopes requested on top of <c>openid</c> and <c>profile</c>.</summary>
    public IList<string> Scopes { get; } = [];

    /// <summary>The claim that carries the user's groups or app roles (Entra ID app roles: <c>roles</c>; Keycloak: often <c>groups</c>).</summary>
    public string RoleClaimType { get; set; } = "roles";

    /// <summary>The claim used as the account's user name (falls back to <c>email</c>, then the subject).</summary>
    public string UserNameClaimType { get; set; } = "preferred_username";

    /// <summary>
    /// External claim value → Memorith role (Viewer, Editor, PrivacyOfficer, Admin), e.g. <c>"memorith-editors": "Editor"</c>.
    /// Claim values that are themselves role names map to that role without an entry.
    /// </summary>
    public IDictionary<string, string> RoleMappings { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Plain-HTTP authorities are allowed only for local identity providers in development.</summary>
    public bool RequireHttpsMetadata { get; set; } = true;
}
