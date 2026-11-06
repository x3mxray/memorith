using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Memorith.Admin.Identity;

/// <summary>Account endpoints that are not pages: sign-out and the OpenID Connect round trip.</summary>
internal static partial class AccountEndpoints
{
    public const string ExternalLoginPath = "/account/external-login";
    public const string ExternalCallbackPath = "/account/external-login/callback";

    public static IEndpointRouteBuilder MapAccountEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        // Form post with the antiforgery token (the layout's sign-out button). Any signed-in user may sign out.
        // No form parameters bind here, so minimal APIs would not enforce the token: check it explicitly.
        endpoints.MapPost("/account/logout", async (HttpContext context, IAntiforgery antiforgery, SignInManager<AdminUser> signInManager) =>
            {
                if (!await antiforgery.IsRequestValidAsync(context).ConfigureAwait(false))
                {
                    return Results.BadRequest();
                }

                await signInManager.SignOutAsync().ConfigureAwait(false);
                return Results.LocalRedirect(AdminIdentityExtensions.LoginPath);
            })
            .RequireAuthorization(policy => policy.RequireAuthenticatedUser());

        endpoints.MapPost(ExternalLoginPath, (
                SignInManager<AdminUser> signInManager, IOptions<AdminSsoOptions> sso, [FromForm] string? returnUrl) =>
            {
                if (!sso.Value.Enabled)
                {
                    return Results.NotFound();
                }

                var redirect = $"{ExternalCallbackPath}?returnUrl={Uri.EscapeDataString(LocalUrl.OrHome(returnUrl))}";
                var properties = signInManager.ConfigureExternalAuthenticationProperties(AdminSsoOptions.Scheme, redirect);
                return Results.Challenge(properties, [AdminSsoOptions.Scheme]);
            })
            .AllowAnonymous();

        endpoints.MapGet(ExternalCallbackPath, ExternalCallbackAsync).AllowAnonymous();
        return endpoints;
    }

    private static async Task<IResult> ExternalCallbackAsync(
        HttpContext context,
        SignInManager<AdminUser> signInManager,
        UserManager<AdminUser> userManager,
        IOptions<AdminSsoOptions> ssoOptions,
        ILoggerFactory loggerFactory,
        string? returnUrl)
    {
        var sso = ssoOptions.Value;
        var logger = loggerFactory.CreateLogger("Memorith.Admin.Sso");
        if (!sso.Enabled)
        {
            return Results.NotFound();
        }

        var info = await signInManager.GetExternalLoginInfoAsync().ConfigureAwait(false);
        if (info is null)
        {
            return Fail("external-failed");
        }

        var roles = SsoRoleMapper.Map(info.Principal, sso);
        if (roles.Count == 0)
        {
            LogNoRole(logger, info.LoginProvider);
            return await FailAndSignOutAsync("no-role").ConfigureAwait(false);
        }

        var user = await userManager.FindByLoginAsync(info.LoginProvider, info.ProviderKey).ConfigureAwait(false);
        if (user is null)
        {
            var userName = info.Principal.FindFirstValue(sso.UserNameClaimType)
                ?? info.Principal.FindFirstValue("email")
                ?? $"sso-{info.ProviderKey}";

            // Never attach a company identity to an existing local account by name: that would let whoever controls
            // the name at the identity provider take over the local (break-glass) account.
            if (await userManager.FindByNameAsync(userName).ConfigureAwait(false) is not null)
            {
                LogNameTaken(logger);
                return await FailAndSignOutAsync("name-taken").ConfigureAwait(false);
            }

            user = new AdminUser(userName) { Email = info.Principal.FindFirstValue("email") };
            var created = await userManager.CreateAsync(user).ConfigureAwait(false);
            if (created.Succeeded)
            {
                created = await userManager.AddLoginAsync(user, info).ConfigureAwait(false);
            }

            if (!created.Succeeded)
            {
                LogCreateFailed(logger, string.Join("; ", created.Errors.Select(e => e.Code)));
                return await FailAndSignOutAsync("external-failed").ConfigureAwait(false);
            }
        }

        if (await userManager.IsLockedOutAsync(user).ConfigureAwait(false))
        {
            return await FailAndSignOutAsync("locked").ConfigureAwait(false);
        }

        // The identity provider is the source of truth for the roles of a company account.
        var current = await userManager.GetRolesAsync(user).ConfigureAwait(false);
        var toRemove = current.Except(roles, StringComparer.Ordinal).ToList();
        var toAdd = roles.Except(current, StringComparer.Ordinal).ToList();
        if (toRemove.Count > 0)
        {
            await userManager.RemoveFromRolesAsync(user, toRemove).ConfigureAwait(false);
        }

        if (toAdd.Count > 0)
        {
            await userManager.AddToRolesAsync(user, toAdd).ConfigureAwait(false);
        }

        await context.SignOutAsync(IdentityConstants.ExternalScheme).ConfigureAwait(false);
        await signInManager.SignInAsync(user, isPersistent: false, authenticationMethod: info.LoginProvider).ConfigureAwait(false);
        LogSignedIn(logger, info.LoginProvider);
        return Results.LocalRedirect(LocalUrl.OrHome(returnUrl));

        static IResult Fail(string error) => Results.LocalRedirect($"{AdminIdentityExtensions.LoginPath}?error={error}");

        async Task<IResult> FailAndSignOutAsync(string error)
        {
            await context.SignOutAsync(IdentityConstants.ExternalScheme).ConfigureAwait(false);
            return Fail(error);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Company sign-in through {Provider} refused: no claim maps to a Memorith role")]
    private static partial void LogNoRole(ILogger logger, string provider);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Company sign-in refused: a local account already uses that user name")]
    private static partial void LogNameTaken(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not create the account for a company sign-in: {Errors}")]
    private static partial void LogCreateFailed(ILogger logger, string errors);

    [LoggerMessage(Level = LogLevel.Information, Message = "Company sign-in through {Provider} succeeded")]
    private static partial void LogSignedIn(ILogger logger, string provider);
}
