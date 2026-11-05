using System.Security.Claims;
using System.Text.Encodings.Web;
using Memorith.Core.Access;
using Memorith.Core.Tenancy;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Memorith.Api.Authentication;

public static class ApiKeyDefaults
{
    public const string Scheme = "ApiKey";

    /// <summary>The header that carries the key. <c>Authorization: Bearer &lt;key&gt;</c> works too.</summary>
    public const string HeaderName = "X-Api-Key";

    public const string TenantClaim = "tenant_id";
    public const string ClientClaim = "client_id";
    public const string ScopeClaim = "scope";
}

/// <summary>
/// Authenticates machine callers by API key (architecture §9). The key's SHA-256 is looked up in
/// <c>api_client</c>; a match makes the request run for that client's tenant: the handler sets the
/// request's <see cref="ITenantContext"/>, and nothing in the request can choose another tenant.
/// </summary>
internal sealed class ApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IApiClientStore clients,
    TenantContext tenantContext)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var key = ReadKey(Request);
        if (key is null)
        {
            return AuthenticateResult.NoResult();
        }

        if (!ApiKeys.LooksLikeKey(key))
        {
            return AuthenticateResult.Fail("Invalid API key.");
        }

        var client = await clients.FindActiveByKeyHashAsync(ApiKeys.Hash(key), Context.RequestAborted).ConfigureAwait(false);
        if (client is null)
        {
            return AuthenticateResult.Fail("Invalid API key.");
        }

        tenantContext.SetTenant(client.TenantId);

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, client.Id.ToString()),
            new(ClaimTypes.Name, client.Name),
            new(ApiKeyDefaults.ClientClaim, client.Id.ToString()),
            new(ApiKeyDefaults.TenantClaim, client.TenantId.ToString()),
        };
        claims.AddRange(client.Scopes.Select(s => new Claim(ApiKeyDefaults.ScopeClaim, s)));
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, ApiKeyDefaults.Scheme));
        return AuthenticateResult.Success(new AuthenticationTicket(principal, ApiKeyDefaults.Scheme));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.Headers.WWWAuthenticate = ApiKeyDefaults.Scheme;
        return base.HandleChallengeAsync(properties);
    }

    private static string? ReadKey(HttpRequest request)
    {
        if (request.Headers.TryGetValue(ApiKeyDefaults.HeaderName, out var header) && !string.IsNullOrWhiteSpace(header))
        {
            return header.ToString().Trim();
        }

        var authorization = request.Headers.Authorization.ToString();
        const string bearer = "Bearer ";
        return authorization.StartsWith(bearer, StringComparison.OrdinalIgnoreCase)
            ? authorization[bearer.Length..].Trim()
            : null;
    }
}

public static class ClaimsPrincipalExtensions
{
    /// <summary>The tenant of an API-key caller.</summary>
    public static Guid GetTenantId(this ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return Guid.TryParse(user.FindFirstValue(ApiKeyDefaults.TenantClaim), out var tenantId)
            ? tenantId
            : throw new InvalidOperationException("The caller has no tenant.");
    }
}
