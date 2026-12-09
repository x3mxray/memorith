using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Memorith.Core.Cdp;
using Microsoft.Extensions.Options;
using Polly.RateLimiting;
using Polly.Timeout;

namespace Memorith.Connectors.Sitecore;

/// <summary>A CDP call that failed for good: a non-transient HTTP error, or a transient one after every retry.</summary>
public sealed class CdpException : Exception
{
    public CdpException()
    {
    }

    public CdpException(string message)
        : base(message)
    {
    }

    public CdpException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public CdpException(string message, HttpStatusCode? statusCode, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
    }

    /// <summary>CDP's answer, when there was one.</summary>
    public HttpStatusCode? StatusCode { get; }
}

/// <summary>
/// <see cref="ICdpClient"/> over the Sitecore CDP Guest REST API v2.1 (Basic auth: client key + API token) and the Edge
/// proxy for custom events. Rate limiting and retries (429, 408, 5xx, timeouts, honouring <c>Retry-After</c>) are the
/// HTTP clients' resilience pipeline (<see cref="CdpServiceCollectionExtensions.AddSitecoreCdp"/>); this class maps the
/// API: paths, bodies, the PATCH-or-create upsert and the 404s that mean "not there".
/// </summary>
public sealed class CdpClient : ICdpClient
{
    public const string RestClientName = "Memorith.Cdp";
    public const string EventsClientName = "Memorith.Cdp.Events";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IOptions<CdpOptions> _options;
    private readonly TimeProvider _timeProvider;

    public CdpClient(IHttpClientFactory httpClientFactory, IOptions<CdpOptions> options, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _httpClientFactory = httpClientFactory;
        _options = options;
        _timeProvider = timeProvider;
    }

    private CdpOptions Options => _options.Value;

    public async Task<CdpGuest?> GetGuestAsync(string guestRef, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(guestRef);
        using var activity = Start("cdp.guest.get");
        using var response = await SendRestAsync(HttpMethod.Get, GuestPath(guestRef), null, "guest_get", cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, "get guest", cancellationToken).ConfigureAwait(false);
        var root = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        var identifiers = new List<CdpIdentifier>();
        if (root.TryGetProperty("identifiers", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
            {
                if (String(item, "provider") is { } provider && String(item, "id") is { } id)
                {
                    identifiers.Add(new CdpIdentifier(provider, id));
                }
            }
        }

        return new CdpGuest(String(root, "ref") ?? guestRef, String(root, "guestType"), identifiers);
    }

    public async Task<string?> FindGuestRefAsync(CdpIdentifier identifier, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(identifier);
        ArgumentException.ThrowIfNullOrWhiteSpace(identifier.Provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(identifier.Id);
        using var activity = Start("cdp.guest.find");
        var path = string.Create(
            CultureInfo.InvariantCulture,
            $"/v2.1/guests?identifiers.provider={Uri.EscapeDataString(identifier.Provider)}&identifiers.id={Uri.EscapeDataString(identifier.Id)}&limit=1");
        using var response = await SendRestAsync(HttpMethod.Get, path, null, "guest_find", cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "find guest", cancellationToken).ConfigureAwait(false);
        var root = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array || items.GetArrayLength() == 0)
        {
            return null;
        }

        // The reference is the last segment of items[].href (the API documents it that way).
        var href = String(items[0], "href");
        var guestRef = href is null ? null : href.TrimEnd('/')[(href.TrimEnd('/').LastIndexOf('/') + 1)..];
        activity?.SetTag("memorith.cdp.found", guestRef is not null);
        return string.IsNullOrWhiteSpace(guestRef) ? null : guestRef;
    }

    public async Task<IReadOnlyDictionary<string, object>?> GetDataExtensionAsync(string guestRef, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(guestRef);
        using var activity = Start("cdp.extension.get");
        using var response = await SendRestAsync(HttpMethod.Get, ExtensionPath(guestRef), null, "extension_get", cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, "get data extension", cancellationToken).ConfigureAwait(false);
        var root = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        var values = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var property in root.EnumerateObject())
        {
            if (CdpKeys.Reserved.Contains(property.Name, StringComparer.Ordinal) || ToValue(property.Value) is not { } value)
            {
                continue;
            }

            values[property.Name] = value;
        }

        activity?.SetTag("memorith.cdp.keys", values.Count);
        return values;
    }

    public async Task<CdpExtensionWrite> UpsertDataExtensionAsync(
        string guestRef, IReadOnlyDictionary<string, object> values, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(guestRef);
        ArgumentNullException.ThrowIfNull(values);
        ValidateValues(values);
        using var activity = Start("cdp.extension.upsert");
        activity?.SetTag("memorith.cdp.keys", values.Count);

        // PATCH keeps the extension's other keys; when the guest has no such extension it is 404, and it is created.
        var body = new JsonObject();
        foreach (var (key, value) in values)
        {
            body[key] = JsonValue.Create(value);
        }

        using (var patch = await SendRestAsync(HttpMethod.Patch, ExtensionPath(guestRef), body, "extension_patch", cancellationToken).ConfigureAwait(false))
        {
            if (patch.StatusCode != HttpStatusCode.NotFound)
            {
                await EnsureSuccessAsync(patch, "update data extension", cancellationToken).ConfigureAwait(false);
                return Done(activity, CdpExtensionWrite.Updated);
            }
        }

        var create = body.DeepClone().AsObject();
        create["name"] = Options.DataExtension;
        using (var post = await SendRestAsync(HttpMethod.Post, GuestPath(guestRef) + "/extensions", create, "extension_create", cancellationToken).ConfigureAwait(false))
        {
            switch (post.StatusCode)
            {
                case HttpStatusCode.NotFound:
                    return Done(activity, CdpExtensionWrite.GuestNotFound);
                case HttpStatusCode.Conflict:
                    // Created by someone else between the two calls: the PATCH now finds it.
                    break;
                default:
                    await EnsureSuccessAsync(post, "create data extension", cancellationToken).ConfigureAwait(false);
                    return Done(activity, CdpExtensionWrite.Created);
            }
        }

        using var retry = await SendRestAsync(HttpMethod.Patch, ExtensionPath(guestRef), body, "extension_patch", cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(retry, "update data extension", cancellationToken).ConfigureAwait(false);
        return Done(activity, CdpExtensionWrite.Updated);
    }

    public async Task<bool> DeleteDataExtensionKeysAsync(string guestRef, IReadOnlyCollection<string> keys, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(guestRef);
        ArgumentNullException.ThrowIfNull(keys);

        // Never send the call without names: CDP then empties the whole extension.
        if (keys.Count == 0)
        {
            return true;
        }

        foreach (var key in keys)
        {
            if (!CdpKeys.IsValid(key))
            {
                throw new ArgumentException($"'{key}' is not a valid CDP data extension key (alphanumeric camelCase).", nameof(keys));
            }
        }

        using var activity = Start("cdp.extension.delete_keys");
        activity?.SetTag("memorith.cdp.keys", keys.Count);
        var path = ExtensionPath(guestRef) + "/fields?name=" + Uri.EscapeDataString(string.Join('|', keys));
        using var response = await SendRestAsync(HttpMethod.Delete, path, null, "extension_delete_keys", cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }

        await EnsureSuccessAsync(response, "delete data extension keys", cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<string?> SendEventAsync(CdpEvent cdpEvent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(cdpEvent);
        ArgumentException.ThrowIfNullOrWhiteSpace(cdpEvent.BrowserId);
        if (string.IsNullOrWhiteSpace(cdpEvent.Type) || !cdpEvent.Type.All(c => c is (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_'))
        {
            throw new ArgumentException($"Event type '{cdpEvent.Type}' must be upper case letters, digits and '_'.", nameof(cdpEvent));
        }

        ArgumentNullException.ThrowIfNull(cdpEvent.Ext);
        foreach (var (key, value) in cdpEvent.Ext)
        {
            if (!CdpKeys.IsValid(key) || !CdpKeys.IsValidValue(value))
            {
                throw new ArgumentException($"Event ext '{key}' must be a camelCase key with a string, boolean or number value.", nameof(cdpEvent));
            }
        }

        var options = Options;
        var errors = options.Validate(events: true).Where(e => e.StartsWith("Cdp:Events", StringComparison.Ordinal)).ToList();
        if (errors.Count > 0)
        {
            throw new InvalidOperationException(string.Join(" ", errors));
        }

        using var activity = Start("cdp.event.send");
        activity?.SetTag("memorith.cdp.event_type", cdpEvent.Type);
        var events = options.Events;
        var ext = new JsonObject();
        foreach (var (key, value) in cdpEvent.Ext)
        {
            ext[key] = JsonValue.Create(value);
        }

        // The shape Cloud SDK sends; Edge fills in client_key and pos from the context ID and site.
        var body = new JsonObject
        {
            ["browser_id"] = cdpEvent.BrowserId,
            ["channel"] = events.Channel,
            ["client_key"] = string.Empty,
            ["currency"] = events.Currency,
            ["language"] = events.Language,
            ["page"] = string.IsNullOrWhiteSpace(cdpEvent.Page) ? events.Page : cdpEvent.Page,
            ["pos"] = string.Empty,
            ["requested_at"] = _timeProvider.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
            ["type"] = cdpEvent.Type,
            ["ext"] = ext,
        };
        var uri = new Uri(
            events.EdgeUrl!,
            $"/v1/events/v1.2/events?sitecoreContextId={Uri.EscapeDataString(events.ContextId!.Trim())}&siteId={Uri.EscapeDataString(events.SiteId!.Trim())}");
        using var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = JsonContent.Create(body, options: Json) };
        using var response = await SendAsync(EventsClientName, request, "event_send", cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "send event", cancellationToken).ConfigureAwait(false);
        var root = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        if (String(root, "status") is { } status && !string.Equals(status, "OK", StringComparison.OrdinalIgnoreCase))
        {
            throw new CdpException($"CDP did not accept event {cdpEvent.Type}: status {status}.", response.StatusCode);
        }

        return String(root, "ref");
    }

    public async Task<string?> RunPersonalizationAsync(string browserId, string friendlyId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(browserId);
        ArgumentException.ThrowIfNullOrWhiteSpace(friendlyId);
        if (!friendlyId.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
        {
            throw new ArgumentException($"Friendly id '{friendlyId}' must be letters, digits, '_' or '-'.", nameof(friendlyId));
        }

        var options = Options;
        var errors = options.Validate(events: true).Where(e => e.StartsWith("Cdp:Events", StringComparison.Ordinal)).ToList();
        if (errors.Count > 0)
        {
            throw new InvalidOperationException(string.Join(" ", errors));
        }

        using var activity = Start("cdp.personalization.run");
        activity?.SetTag("memorith.cdp.friendly_id", friendlyId);
        var events = options.Events;

        // The shape the Skywings head's SE Inspect route sends (2026-12-09); siteId must be the site's analytics identifier.
        var body = new JsonObject
        {
            ["clientKey"] = string.Empty,
            ["channel"] = "web",
            ["pointOfSale"] = "default",
            ["browserId"] = browserId.Trim(),
            ["friendlyId"] = friendlyId,
        };
        var uri = new Uri(events.EdgeUrl!, $"/v1/personalize/v2/callFlows?siteId={Uri.EscapeDataString(events.SiteId!.Trim())}");
        using var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = JsonContent.Create(body, options: Json) };
        request.Headers.Add("x-sitecore-contextid", events.ContextId!.Trim());
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await SendAsync(EventsClientName, request, "personalization_run", cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, $"run personalization {friendlyId}", cancellationToken).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var parsed = JsonDocument.Parse(text);
        }
        catch (JsonException ex)
        {
            throw new CdpException($"Personalization {friendlyId} returned a response that is not JSON ({ex.Message}).", response.StatusCode, ex);
        }

        return text;
    }

    internal static void ValidateValues(IReadOnlyDictionary<string, object> values)
    {
        if (values.Count == 0)
        {
            throw new ArgumentException("At least one key-value pair is needed.", nameof(values));
        }

        if (values.Count > CdpKeys.MaxKeysPerExtension)
        {
            throw new ArgumentException($"A data extension holds at most {CdpKeys.MaxKeysPerExtension} keys; got {values.Count}.", nameof(values));
        }

        foreach (var (key, value) in values)
        {
            if (!CdpKeys.IsValid(key))
            {
                throw new ArgumentException($"'{key}' is not a valid CDP data extension key (alphanumeric camelCase, e.g. memoryTravelParty).", nameof(values));
            }

            if (!CdpKeys.IsValidValue(value))
            {
                throw new ArgumentException($"The value of '{key}' must be a string, boolean or number, not {value?.GetType().Name ?? "null"}.", nameof(values));
            }
        }
    }

    private static CdpExtensionWrite Done(Activity? activity, CdpExtensionWrite outcome)
    {
        activity?.SetTag("memorith.cdp.outcome", outcome.ToString());
        return outcome;
    }

    private static Activity? Start(string name) => CdpTelemetry.Source.StartActivity(name);

    private static string GuestPath(string guestRef) => "/v2.1/guests/" + Uri.EscapeDataString(guestRef.Trim());

    private string ExtensionPath(string guestRef) => GuestPath(guestRef) + "/extensions/" + Options.DataExtension;

    private async Task<HttpResponseMessage> SendRestAsync(HttpMethod method, string pathAndQuery, JsonNode? body, string operation, CancellationToken cancellationToken)
    {
        var options = Options;
        var errors = options.Validate();
        if (errors.Count > 0)
        {
            throw new InvalidOperationException(string.Join(" ", errors));
        }

        var request = new HttpRequestMessage(method, new Uri(options.BaseUrl!, pathAndQuery));
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ClientKey!.Trim()}:{options.ApiToken!.Trim()}")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: Json);
        }

        using (request)
        {
            return await SendAsync(RestClientName, request, operation, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(string clientName, HttpRequestMessage request, string operation, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await _httpClientFactory.CreateClient(clientName).SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutRejectedException or RateLimiterRejectedException
                                   || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            CdpTelemetry.Requests.Add(1, Tag("operation", operation), Tag("http.response.status_code", 0));
            throw new CdpException($"CDP {operation} failed after retries: {ex.Message}", null, ex);
        }

        CdpTelemetry.Requests.Add(1, Tag("operation", operation), Tag("http.response.status_code", (int)response.StatusCode));
        return response;
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, string what, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var hint = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
            ? " (check Cdp:ClientKey, Cdp:ApiToken and that Cdp:BaseUrl is the tenant's region)"
            : string.Empty;
        throw new CdpException(
            $"CDP could not {what}: {(int)response.StatusCode} {response.ReasonPhrase}{hint}: {Truncate(text)}", response.StatusCode);
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            using var document = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), cancellationToken: cancellationToken).ConfigureAwait(false);
            return document.RootElement.ValueKind == JsonValueKind.Object
                ? document.RootElement.Clone()
                : throw new CdpException("CDP returned JSON that is not an object.", response.StatusCode);
        }
        catch (JsonException ex)
        {
            throw new CdpException($"CDP returned a response that is not JSON ({ex.Message}).", response.StatusCode, ex);
        }
    }

    private static object? ToValue(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number when element.TryGetInt64(out var whole) => whole,
        JsonValueKind.Number => element.GetDouble(),
        _ => null,
    };

    private static string? String(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string Truncate(string text) => text.Length <= 500 ? text : string.Concat(text.AsSpan(0, 500), "…");

    private static KeyValuePair<string, object?> Tag(string key, object? value) => new(key, value);
}

/// <summary>Spans and counters of the CDP client (picked up by ServiceDefaults through the <c>Memorith.</c> prefix).</summary>
public static class CdpTelemetry
{
    public const string Name = "Memorith.Cdp";

    internal static readonly ActivitySource Source = new(Name);

    private static readonly Meter Meter = new(Name);

    /// <summary>CDP responses by <c>operation</c> and <c>http.response.status_code</c> (0: no answer after retries).</summary>
    internal static readonly Counter<long> Requests = Meter.CreateCounter<long>("memorith.cdp.requests", description: "Sitecore CDP responses, by operation and HTTP status code.");

    /// <summary>Retried CDP requests (429, 408, 5xx, timeouts, network errors), by <c>client</c>.</summary>
    internal static readonly Counter<long> Retries = Meter.CreateCounter<long>("memorith.cdp.retries", description: "Sitecore CDP requests retried after a transient failure.");
}
