using Memorith.Core.Cdp;

namespace Memorith.Connectors.Sitecore;

/// <summary>
/// The <c>Cdp</c> configuration section: the Sitecore CDP Guest REST API v2.1 (T4.1) and custom events through the
/// Edge proxy. <see cref="ClientKey"/> and <see cref="ApiToken"/> are secrets (user-secrets or the hosting secret store,
/// never appsettings); in CDP they are under Settings → API access.
/// </summary>
public sealed class CdpOptions
{
    public const string SectionName = "Cdp";

    /// <summary>
    /// The tenant's regional REST host: <c>https://api-engage-eu.sitecorecloud.io</c> (EU), <c>-us</c>, <c>-ap</c> or
    /// <c>-jpe</c>. A wrong region answers 401 for valid credentials.
    /// </summary>
    public Uri? BaseUrl { get; set; }

    /// <summary>The CDP client key: the Basic auth user name. Also what the Edge proxy returns with every event.</summary>
    public string? ClientKey { get; set; }

    /// <summary>The CDP API token: the Basic auth password. Secret.</summary>
    public string? ApiToken { get; set; }

    /// <summary>
    /// The data extension Memorith writes (<c>ext</c>, <c>ext1</c> … <c>ext5</c>). Use one no other system writes to:
    /// keys must be unique across a guest's extensions anyway.
    /// </summary>
    public string DataExtension { get; set; } = "ext";

    /// <summary>Timeout for one attempt.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Requests per second this process sends to CDP at most (token bucket; excess requests wait). CDP documents no
    /// limit for the Guest REST API; it answers 429 when overloaded, which <see cref="Retry"/> handles.
    /// </summary>
    public int RequestsPerSecond { get; set; } = 10;

    public CdpRetryOptions Retry { get; set; } = new();

    public CdpEventOptions Events { get; set; } = new();

    /// <summary>Every problem with the section, for the REST API (and the events, when <paramref name="events"/>).</summary>
    public IReadOnlyList<string> Validate(bool events = false)
    {
        var errors = new List<string>();
        if (BaseUrl is null || !BaseUrl.IsAbsoluteUri || BaseUrl.Scheme is not ("https" or "http"))
        {
            errors.Add("Cdp:BaseUrl must be the tenant's CDP REST host, e.g. https://api-engage-eu.sitecorecloud.io.");
        }

        if (string.IsNullOrWhiteSpace(ClientKey))
        {
            errors.Add("Cdp:ClientKey is required (CDP → Settings → API access; keep it in user-secrets).");
        }

        if (string.IsNullOrWhiteSpace(ApiToken))
        {
            errors.Add("Cdp:ApiToken is required (CDP → Settings → API access; keep it in user-secrets).");
        }

        if (!CdpKeys.ExtensionNames.Contains(DataExtension, StringComparer.Ordinal))
        {
            errors.Add($"Cdp:DataExtension '{DataExtension}' must be one of {string.Join(", ", CdpKeys.ExtensionNames)}.");
        }

        if (Timeout <= TimeSpan.Zero)
        {
            errors.Add("Cdp:Timeout must be positive.");
        }

        if (RequestsPerSecond < 1)
        {
            errors.Add("Cdp:RequestsPerSecond must be 1 or more.");
        }

        if (Retry.MaxAttempts < 1 || Retry.BaseDelay < TimeSpan.Zero || Retry.MaxDelay < Retry.BaseDelay)
        {
            errors.Add("Cdp:Retry needs MaxAttempts ≥ 1 and 0 ≤ BaseDelay ≤ MaxDelay.");
        }

        if (events)
        {
            if (Events.EdgeUrl is null || !Events.EdgeUrl.IsAbsoluteUri)
            {
                errors.Add("Cdp:Events:EdgeUrl must be an absolute URL.");
            }

            if (string.IsNullOrWhiteSpace(Events.ContextId))
            {
                errors.Add("Cdp:Events:ContextId is required to send events (the site's Live context ID, as the head's SITECORE_EDGE_CONTEXT_ID).");
            }

            if (string.IsNullOrWhiteSpace(Events.SiteId))
            {
                errors.Add("Cdp:Events:SiteId is required to send events (the site name, e.g. skywings).");
            }
        }

        return errors;
    }
}

/// <summary><c>Cdp:Retry</c>: 429, 408, 5xx, timeouts and network errors are retried with exponential backoff and jitter, or after the response's <c>Retry-After</c>.</summary>
public sealed class CdpRetryOptions
{
    /// <summary>Attempts in total, the first included.</summary>
    public int MaxAttempts { get; set; } = 5;

    public TimeSpan BaseDelay { get; set; } = TimeSpan.FromSeconds(1);

    public TimeSpan MaxDelay { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// <c>Cdp:Events</c>: custom events go through the Sitecore Edge proxy, the route Cloud SDK uses. It needs no CDP
/// credentials and no point of sale: Edge resolves the tenant from the context ID and site (tried 2026-12-03).
/// </summary>
public sealed class CdpEventOptions
{
    public Uri? EdgeUrl { get; set; } = new("https://edge-platform.sitecorecloud.io");

    /// <summary>The site's Experience Edge Live context ID.</summary>
    public string? ContextId { get; set; }

    /// <summary>The SitecoreAI site name (<c>siteId</c>), e.g. <c>skywings</c>.</summary>
    public string? SiteId { get; set; }

    public string Channel { get; set; } = "WEB";

    public string Language { get; set; } = "en";

    public string Currency { get; set; } = "USD";

    /// <summary>
    /// The <c>page</c> sent with an event that names none (events sent from a server). Edge rejects an empty page
    /// (400, checked 2026-12-04).
    /// </summary>
    public string Page { get; set; } = "memorith";
}
