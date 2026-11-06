using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace Memorith.Admin.Identity;

public static class AdminIdentityExtensions
{
    /// <summary>
    /// Optional connection string for the admin identity schema (<c>ConnectionStrings:admin-identity</c>). When absent,
    /// the Memorith database (<c>ConnectionStrings:memorith</c>) is used. Set it to connect as a different login (the
    /// <c>memorith_admin</c> role in production) or to move the schema to its own database.
    /// </summary>
    public const string ConnectionStringName = "admin-identity";

    public const string FallbackConnectionStringName = "memorith";

    public const string IdentitySectionName = "Admin:Identity";

    public const string LoginPath = "/account/login";

    public const string AccessDeniedPath = "/account/access-denied";

    /// <summary>
    /// Registers the admin identity store, ASP.NET Core Identity (password policy and lockout from
    /// <c>Admin:Identity</c>), cookie authentication, optional OpenID Connect (<c>Admin:Sso</c>) and the role policies.
    /// </summary>
    public static WebApplicationBuilder AddMemorithAdminIdentity(this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var services = builder.Services;

        services.AddDbContext<AdminIdentityDbContext>((sp, options) =>
            ConfigureDbContext(options, ResolveConnectionString(sp.GetRequiredService<IConfiguration>())));
        builder.EnrichNpgsqlDbContext<AdminIdentityDbContext>();

        services.AddIdentityCore<AdminUser>(SetDefaults)
            .AddRoles<IdentityRole>()
            .AddEntityFrameworkStores<AdminIdentityDbContext>()
            .AddSignInManager()
            .AddDefaultTokenProviders();
        // Configuration wins over the defaults above (registered after them).
        services.Configure<IdentityOptions>(builder.Configuration.GetSection(IdentitySectionName));

        var authentication = services.AddAuthentication(options =>
        {
            options.DefaultScheme = IdentityConstants.ApplicationScheme;
            options.DefaultSignInScheme = IdentityConstants.ExternalScheme;
        });
        authentication.AddIdentityCookies();
        services.ConfigureApplicationCookie(options =>
        {
            options.Cookie.Name = "memorith.admin";
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Lax;
            options.LoginPath = LoginPath;
            options.LogoutPath = "/account/logout";
            options.AccessDeniedPath = AccessDeniedPath;
            options.ExpireTimeSpan = TimeSpan.FromHours(8);
            options.SlidingExpiration = true;
        });

        var ssoSection = builder.Configuration.GetSection(AdminSsoOptions.SectionName);
        services.Configure<AdminSsoOptions>(ssoSection);
        var sso = ssoSection.Get<AdminSsoOptions>() ?? new AdminSsoOptions();
        if (sso.Enabled)
        {
            AddOpenIdConnect(authentication, sso);
        }

        services.AddAuthorization(AdminPolicies.Configure);
        services.AddCascadingAuthenticationState();
        services.AddScoped<AuthenticationStateProvider, IdentityRevalidatingAuthenticationStateProvider>();
        return builder;
    }

    internal static string ResolveConnectionString(IConfiguration configuration) =>
        configuration.GetConnectionString(ConnectionStringName)
        ?? configuration.GetConnectionString(FallbackConnectionStringName)
        ?? throw new InvalidOperationException(
            $"Connection string '{FallbackConnectionStringName}' is missing. Run through the AppHost or set ConnectionStrings__{FallbackConnectionStringName}.");

    internal static void ConfigureDbContext(DbContextOptionsBuilder options, string connectionString) =>
        options
            .UseNpgsql(connectionString, npgsql =>
                npgsql.MigrationsHistoryTable("__ef_migrations_history", AdminIdentityDbContext.Schema))
            .UseSnakeCaseNamingConvention();

    private static void SetDefaults(IdentityOptions options)
    {
        // Defaults; every value can be overridden under Admin:Identity (e.g. Admin__Identity__Password__RequiredLength).
        options.Password.RequiredLength = 12;
        options.Password.RequiredUniqueChars = 4;
        options.Password.RequireDigit = true;
        options.Password.RequireLowercase = true;
        options.Password.RequireUppercase = true;
        options.Password.RequireNonAlphanumeric = false;

        options.Lockout.AllowedForNewUsers = true;
        options.Lockout.MaxFailedAccessAttempts = 5;
        options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);

        options.SignIn.RequireConfirmedAccount = false;
        options.SignIn.RequireConfirmedEmail = false;
        options.User.RequireUniqueEmail = false;
    }

    private static void AddOpenIdConnect(Microsoft.AspNetCore.Authentication.AuthenticationBuilder authentication, AdminSsoOptions sso)
    {
        if (string.IsNullOrWhiteSpace(sso.Authority) || string.IsNullOrWhiteSpace(sso.ClientId))
        {
            throw new InvalidOperationException("Admin:Sso:Enabled is true, but Admin:Sso:Authority or Admin:Sso:ClientId is missing.");
        }

        authentication.AddOpenIdConnect(AdminSsoOptions.Scheme, sso.DisplayName, options =>
        {
            options.Authority = sso.Authority;
            options.ClientId = sso.ClientId;
            options.ClientSecret = sso.ClientSecret;
            options.ResponseType = OpenIdConnectResponseType.Code;
            options.UsePkce = true;
            options.CallbackPath = sso.CallbackPath;
            options.SignedOutCallbackPath = sso.SignedOutCallbackPath;
            options.RequireHttpsMetadata = sso.RequireHttpsMetadata;
            options.GetClaimsFromUserInfoEndpoint = true;
            options.SaveTokens = false;
            // Keep the provider's claim names (roles, groups, preferred_username) so the role mapping sees them as configured.
            options.MapInboundClaims = false;
            options.SignInScheme = IdentityConstants.ExternalScheme;
            options.TokenValidationParameters.NameClaimType = sso.UserNameClaimType;
            options.TokenValidationParameters.RoleClaimType = sso.RoleClaimType;
            foreach (var scope in sso.Scopes)
            {
                options.Scope.Add(scope);
            }
        });
    }
}
