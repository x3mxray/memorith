using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Memorith.Mcp;

/// <summary>The <c>Memorith</c> section: where the Insights API is and the key to call it with.</summary>
public sealed class MemorithApiOptions
{
    public const string SectionName = "Memorith";

    /// <summary>The Memorith API's base URL, e.g. <c>https://memorith.example.com</c>.</summary>
    public Uri? BaseUrl { get; set; }

    /// <summary>An API key with the scope <c>insights:read</c> (no other scope is needed).</summary>
    public string? ApiKey { get; set; }

    /// <summary>Every problem with the section, for <c>ValidateOnStart</c>.</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (BaseUrl is null || !BaseUrl.IsAbsoluteUri || (BaseUrl.Scheme != Uri.UriSchemeHttps && BaseUrl.Scheme != Uri.UriSchemeHttp))
        {
            errors.Add("Memorith:BaseUrl must be an absolute http(s) URL (environment variable Memorith__BaseUrl).");
        }

        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            errors.Add("Memorith:ApiKey is required: a key with the scope insights:read (environment variable Memorith__ApiKey).");
        }

        return errors;
    }
}

/// <summary>The Insights API failed or refused the request; the message is safe to show to the agent.</summary>
public sealed class InsightsApiException(string message) : Exception(message);

/// <summary>Calls <c>GET /v1/insights/segments</c> and <c>GET /v1/insights/trend</c> and returns their JSON unchanged.</summary>
public sealed class MemorithInsightsClient(HttpClient http)
{
    /// <summary>Configures the client: base address and the <c>X-Api-Key</c> header.</summary>
    public static void Configure(HttpClient http, IOptions<MemorithApiOptions> options)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(options);
        var value = options.Value;
        var baseUrl = value.BaseUrl!.ToString();
        http.BaseAddress = new Uri(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/");
        http.DefaultRequestHeaders.Add("X-Api-Key", value.ApiKey);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("memorith-mcp/1.0");
    }

    public Task<string> SegmentsAsync(string? since, string? trait, CancellationToken cancellationToken) =>
        GetAsync("v1/insights/segments" + Query(("since", since), ("trait", trait)), cancellationToken);

    public Task<string> TrendAsync(string trait, string value, string? since, CancellationToken cancellationToken) =>
        GetAsync("v1/insights/trend" + Query(("trait", trait), ("value", value), ("since", since)), cancellationToken);

    private async Task<string> GetAsync(string path, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(new Uri(path, UriKind.Relative), cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (response.IsSuccessStatusCode)
        {
            return body;
        }

        throw new InsightsApiException(response.StatusCode switch
        {
            HttpStatusCode.BadRequest => "Memorith rejected the request: " + ValidationErrors(body),
            HttpStatusCode.Unauthorized => "Memorith refused the API key (401): check Memorith__ApiKey.",
            HttpStatusCode.Forbidden => "The API key lacks the scope insights:read (403).",
            _ => $"Memorith answered {(int)response.StatusCode} {response.ReasonPhrase}.",
        });
    }

    private static string Query(params (string Name, string? Value)[] parameters)
    {
        var parts = parameters
            .Where(p => !string.IsNullOrWhiteSpace(p.Value))
            .Select(p => $"{p.Name}={Uri.EscapeDataString(p.Value!.Trim())}")
            .ToList();
        return parts.Count == 0 ? string.Empty : "?" + string.Join('&', parts);
    }

    /// <summary>The <c>errors</c> of a validation problem, flattened; the raw body when it isn't one.</summary>
    private static string ValidationErrors(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Object)
            {
                return string.Join(" ", errors.EnumerateObject().SelectMany(e => e.Value.EnumerateArray().Select(v => $"{e.Name}: {v.GetString()}")));
            }
        }
        catch (JsonException)
        {
        }

        return body.Length <= 500 ? body : body[..500];
    }
}
