using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Memorith.Connectors.Sitecore.ExperienceEdge;

/// <summary>A failure the sync cannot recover from: an HTTP error after retries, or GraphQL errors in the response.</summary>
public sealed class ExperienceEdgeException : Exception
{
    public ExperienceEdgeException()
    {
    }

    public ExperienceEdgeException(string message)
        : base(message)
    {
    }

    public ExperienceEdgeException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>One page of a search: the results and where the next page starts.</summary>
internal sealed record EdgePage(IReadOnlyList<JsonElement> Results, string? EndCursor, bool HasNext, int? Total);

/// <summary>
/// Posts GraphQL requests to Experience Edge. Retries 429, 408, 5xx, timeouts and network errors with exponential
/// backoff (or the response's <c>Retry-After</c>), up to <see cref="ExperienceEdgeRetryOptions.MaxAttempts"/>. Any
/// other HTTP error, and any GraphQL <c>errors</c> in a response, throws <see cref="ExperienceEdgeException"/>: a full
/// sync must not go on with part of a page.
/// </summary>
internal sealed partial class ExperienceEdgeClient
{
    public const string HttpClientName = "Memorith.ExperienceEdge";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ExperienceEdgeOptions _options;
    private readonly Uri _endpoint;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;

    public ExperienceEdgeClient(IHttpClientFactory httpClientFactory, ExperienceEdgeOptions options, TimeProvider timeProvider, ILogger logger)
    {
        _httpClientFactory = httpClientFactory;
        _options = options;
        _endpoint = options.ResolveEndpoint();
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task<EdgePage> SearchAsync(string document, IReadOnlyDictionary<string, object?> variables, string kind, CancellationToken cancellationToken)
    {
        using var activity = ExperienceEdgeTelemetry.Source.StartActivity("catalog.edge.page");
        activity?.SetTag("memorith.catalog.kind", kind);

        using var body = await PostAsync(document, variables, kind, cancellationToken).ConfigureAwait(false);
        var page = ReadPage(body.RootElement);
        activity?.SetTag("memorith.catalog.edge.items", page.Results.Count);
        activity?.SetTag("memorith.catalog.edge.has_next", page.HasNext);
        return page;
    }

    private async Task<JsonDocument> PostAsync(string document, IReadOnlyDictionary<string, object?> variables, string kind, CancellationToken cancellationToken)
    {
        var retry = _options.Retry;
        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint)
            {
                Content = JsonContent.Create(new { query = document, variables }),
            };
            if (!string.IsNullOrWhiteSpace(_options.ApiKey))
            {
                request.Headers.TryAddWithoutValidation("sc_apikey", _options.ApiKey.Trim());
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_options.Timeout);

            string failure;
            TimeSpan? retryAfter = null;
            try
            {
                var client = _httpClientFactory.CreateClient(HttpClientName);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token).ConfigureAwait(false);
                ExperienceEdgeTelemetry.Requests.Add(1, Tag("memorith.catalog.kind", kind), Tag("http.response.status_code", (int)response.StatusCode));
                if (response.IsSuccessStatusCode)
                {
                    var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                    await using (stream.ConfigureAwait(false))
                    {
                        try
                        {
                            return await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token).ConfigureAwait(false);
                        }
                        catch (JsonException ex)
                        {
                            throw new ExperienceEdgeException($"Experience Edge returned a response that is not JSON ({ex.Message}).", ex);
                        }
                    }
                }

                if (!IsTransient(response.StatusCode))
                {
                    var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    throw new ExperienceEdgeException(
                        $"Experience Edge answered {(int)response.StatusCode} {response.ReasonPhrase}{Hint(response.StatusCode)}: {Truncate(text)}");
                }

                failure = $"{(int)response.StatusCode} {response.ReasonPhrase}";
                retryAfter = RetryAfter(response);
            }
            catch (HttpRequestException ex)
            {
                failure = ex.Message;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                failure = $"no answer within {_options.Timeout}";
            }

            if (attempt >= retry.MaxAttempts)
            {
                throw new ExperienceEdgeException($"Experience Edge request for kind '{kind}' failed after {attempt} attempt(s): {failure}.");
            }

            var delay = retryAfter is { } after ? Min(after, retry.MaxDelay) : Backoff(attempt);
            ExperienceEdgeTelemetry.Retries.Add(1, Tag("memorith.catalog.kind", kind));
            LogRetry(_logger, kind, attempt, failure, delay);
            await Task.Delay(delay, _timeProvider, cancellationToken).ConfigureAwait(false);
        }
    }

    private static EdgePage ReadPage(JsonElement root)
    {
        if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
        {
            var messages = errors.EnumerateArray()
                .Select(e => e.ValueKind == JsonValueKind.Object && e.TryGetProperty("message", out var m) ? m.GetString() : e.GetRawText())
                .Where(m => !string.IsNullOrWhiteSpace(m))
                .ToList();
            var complex = messages.Any(m => m!.Contains("complex", StringComparison.OrdinalIgnoreCase));
            throw new ExperienceEdgeException(
                $"Experience Edge returned GraphQL errors: {string.Join("; ", messages)}"
                + (complex ? " (lower Catalog:Edge:PageSize, or select fewer fields in a custom query)" : string.Empty));
        }

        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("search", out var search) || search.ValueKind != JsonValueKind.Object)
        {
            throw new ExperienceEdgeException("Experience Edge returned no data.search; a custom query must select search { pageInfo results }.");
        }

        var results = search.TryGetProperty("results", out var r) && r.ValueKind == JsonValueKind.Array
            ? r.EnumerateArray().Select(e => e.Clone()).ToList()
            : [];
        string? endCursor = null;
        var hasNext = false;
        if (search.TryGetProperty("pageInfo", out var pageInfo) && pageInfo.ValueKind == JsonValueKind.Object)
        {
            endCursor = pageInfo.TryGetProperty("endCursor", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
            hasNext = pageInfo.TryGetProperty("hasNext", out var h) && h.ValueKind == JsonValueKind.True;
        }

        int? total = search.TryGetProperty("total", out var t) && t.TryGetInt32(out var count) ? count : null;
        return new EdgePage(results, endCursor, hasNext, total);
    }

    private static bool IsTransient(HttpStatusCode status) =>
        status is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout || (int)status >= 500;

    private static string Hint(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => " (check Catalog:Edge:ApiKey or Catalog:Edge:ContextId)",
        _ => string.Empty,
    };

    private TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter is not { } header)
        {
            return null;
        }

        if (header.Delta is { } delta)
        {
            return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        }

        if (header.Date is { } date)
        {
            var wait = date - _timeProvider.GetUtcNow();
            return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
        }

        return null;
    }

    /// <summary>BaseDelay · 2^(attempt−1), ±20 % jitter, capped at MaxDelay.</summary>
    private TimeSpan Backoff(int attempt)
    {
        var retry = _options.Retry;
        var exponential = retry.BaseDelay.TotalMilliseconds * Math.Pow(2, Math.Min(attempt - 1, 20));
        var jittered = exponential * (0.8 + (Random.Shared.NextDouble() * 0.4));
        return Min(TimeSpan.FromMilliseconds(jittered), retry.MaxDelay);
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private static string Truncate(string text) => text.Length <= 500 ? text : string.Concat(text.AsSpan(0, 500), "…");

    private static KeyValuePair<string, object?> Tag(string key, object? value) => new(key, value);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Experience Edge request for kind {Kind} failed on attempt {Attempt} ({Failure}); retrying in {Delay}")]
    private static partial void LogRetry(ILogger logger, string kind, int attempt, string failure, TimeSpan delay);
}

/// <summary>Span and counters of the Experience Edge source (picked up by ServiceDefaults through the <c>Memorith.</c> prefix).</summary>
internal static class ExperienceEdgeTelemetry
{
    public const string Name = "Memorith.Catalog.Edge";

    public static readonly ActivitySource Source = new(Name);

    private static readonly Meter Meter = new(Name);

    /// <summary>HTTP responses from Edge, by kind and status code.</summary>
    public static readonly Counter<long> Requests = Meter.CreateCounter<long>("memorith.catalog.edge.requests", description: "Experience Edge responses, by item kind and HTTP status code.");

    /// <summary>Retried requests (429, 408, 5xx, timeouts, network errors).</summary>
    public static readonly Counter<long> Retries = Meter.CreateCounter<long>("memorith.catalog.edge.retries", description: "Experience Edge requests retried after a transient failure.");
}
