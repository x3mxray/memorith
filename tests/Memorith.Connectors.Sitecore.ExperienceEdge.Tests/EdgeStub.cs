using System.Text.Json;
using Memorith.Core.Catalog;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Memorith.Connectors.Sitecore.ExperienceEdge.Tests;

/// <summary>A canned answer: status, JSON body and an optional <c>Retry-After</c> header.</summary>
internal sealed record Reply(int Status, string Body, string? RetryAfter = null)
{
    public static Reply File(string name) => new(200, EdgeStub.Response(name));

    public static Reply Json(string body, int status = 200, string? retryAfter = null) => new(status, body, retryAfter);
}

/// <summary>One request Edge received, and the status it was answered with.</summary>
internal sealed record Received(string Body, IReadOnlyDictionary<string, string> Headers, string? ContextId, int Status)
{
    public JsonElement Json
    {
        get
        {
            using var document = JsonDocument.Parse(Body);
            return document.RootElement.Clone();
        }
    }

    public JsonElement Variables => Json.GetProperty("variables");

    public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;
}

/// <summary>
/// A stand-in for the Experience Edge Delivery endpoint: a real HTTP server (Kestrel on a free local port) that answers
/// GraphQL POSTs from rules, plus the travel Edge configuration example
/// (<c>samples/verticals/travel/catalog.edge.settings.json</c>) pointed at it. A rule's replies are served in order and
/// the last one repeats; the first matching rule wins; a request no rule matches gets 404.
/// </summary>
internal sealed class EdgeStub : IAsyncDisposable
{
    public const string ApiKey = "test-delivery-key";
    public const string GraphQlPath = "/api/graphql/v1";
    public const string DestinationTemplate = "{D0000000-0000-0000-0000-00000000DE57}";
    public const string HotelTemplate = "{D0000000-0000-0000-0000-0000000040E1}";

    private readonly List<(Func<Received, bool> Match, Queue<Reply> Replies)> _rules = [];
    private readonly List<Received> _received = [];
    private readonly Lock _lock = new();
    private WebApplication? _app;

    public string Url { get; private set; } = string.Empty;

    /// <summary>The requests Edge received, in order.</summary>
    public IReadOnlyList<Received> Requests
    {
        get
        {
            lock (_lock)
            {
                return [.. _received];
            }
        }
    }

    /// <summary>The status code each request was answered with, in order.</summary>
    public IReadOnlyList<int> Statuses => [.. Requests.Select(r => r.Status)];

    public static string Response(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Responses", name));

    public async Task StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        _app = builder.Build();
        _app.MapPost(GraphQlPath, HandleAsync);
        await _app.StartAsync(TestContext.Current.CancellationToken);
        Url = _app.Urls.First();
    }

    /// <summary>Answers requests matching <paramref name="match"/> with <paramref name="replies"/>, the last one repeating.</summary>
    public void On(Func<Received, bool> match, params Reply[] replies)
    {
        lock (_lock)
        {
            _rules.Add((match, new Queue<Reply>(replies)));
        }
    }

    /// <summary>Answers a kind's query (matched by its template variable) on the first page, or on the page after a cursor.</summary>
    public void Answer(string template, string responseFile, string? after = null) => On(Query(template, after), Reply.File(responseFile));

    /// <summary>Matches a request for <paramref name="template"/> and the page after <paramref name="after"/> (null: the first page).</summary>
    public static Func<Received, bool> Query(string template, string? after = null) => request =>
    {
        var variables = request.Variables;
        var cursor = variables.TryGetProperty("after", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        return variables.TryGetProperty("template", out var t) && t.GetString() == template && cursor == after;
    };

    private async Task HandleAsync(HttpContext context)
    {
        using var reader = new StreamReader(context.Request.Body);
        var body = await reader.ReadToEndAsync(context.RequestAborted);
        var headers = context.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        var contextId = context.Request.Query.TryGetValue("sitecoreContextId", out var id) ? id.ToString() : null;
        var request = new Received(body, headers, contextId, 0);

        Reply reply;
        lock (_lock)
        {
            var rule = _rules.FirstOrDefault(r => r.Match(request));
            reply = rule.Replies is null ? Reply.Json("""{ "message": "no stub" }""", 404)
                : rule.Replies.Count > 1 ? rule.Replies.Dequeue()
                : rule.Replies.Peek();
            _received.Add(request with { Status = reply.Status });
        }

        context.Response.StatusCode = reply.Status;
        context.Response.ContentType = "application/json";
        if (reply.RetryAfter is not null)
        {
            context.Response.Headers.RetryAfter = reply.RetryAfter;
        }

        await context.Response.WriteAsync(reply.Body, context.RequestAborted);
    }

    /// <summary>
    /// The <c>Catalog</c> section with the stub's endpoint, a key and fast retries: the example's section with test
    /// templates (<paramref name="sample"/>), or only <paramref name="overrides"/> on a minimal map (configuration
    /// overlays cannot remove the example's query links).
    /// </summary>
    public IConfigurationSection Section(IDictionary<string, string?>? overrides = null, bool sample = true)
    {
        var values = new Dictionary<string, string?>
        {
            ["Catalog:Edge:Endpoint"] = Url + GraphQlPath,
            ["Catalog:Edge:ApiKey"] = ApiKey,
            ["Catalog:Edge:PageSize"] = "2",
            ["Catalog:Edge:Retry:BaseDelay"] = "00:00:00.010",
            ["Catalog:Edge:Retry:MaxDelay"] = "00:00:00.050",
            ["Catalog:Edge:Retry:MaxAttempts"] = "3",
        };
        if (sample)
        {
            values["Catalog:Edge:Queries:0:Root"] = "{A0000000-0000-0000-0000-00000000DE57}";
            values["Catalog:Edge:Queries:0:Template"] = DestinationTemplate;
            values["Catalog:Edge:Queries:1:Root"] = "{A0000000-0000-0000-0000-0000000040E1}";
            values["Catalog:Edge:Queries:1:Template"] = HotelTemplate;
        }
        else
        {
            values["Catalog:Source"] = "edge";
            values["Catalog:FieldMap:Id"] = "id";
        }

        foreach (var (key, value) in overrides ?? new Dictionary<string, string?>())
        {
            values[key] = value;
        }

        var builder = new ConfigurationBuilder();
        if (sample)
        {
            builder.AddJsonFile(Path.Combine(AppContext.BaseDirectory, "samples", "verticals", "travel", "catalog.edge.settings.json"));
        }

        return builder.AddInMemoryCollection(values).Build().GetSection(CatalogOptions.SectionName);
    }

    /// <summary>The source and mapper as the workers register them.</summary>
    public (ICatalogSource Source, CatalogFieldMapper Mapper, ServiceProvider Services) Build(IDictionary<string, string?>? overrides = null, bool sample = true)
    {
        var services = new ServiceCollection().AddExperienceEdgeCatalogSource(Section(overrides, sample)).BuildServiceProvider();
        return (services.GetRequiredService<ICatalogSource>(), services.GetRequiredService<CatalogFieldMapper>(), services);
    }

    public static async Task<List<CatalogRecord>> ReadAllAsync(ICatalogSource source)
    {
        var records = new List<CatalogRecord>();
        await foreach (var record in source.ReadAsync(TestContext.Current.CancellationToken))
        {
            records.Add(record);
        }

        return records;
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }
    }
}
