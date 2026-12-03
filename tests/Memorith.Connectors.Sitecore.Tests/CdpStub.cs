using System.Text;
using Memorith.Core.Cdp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Memorith.Connectors.Sitecore.Tests;

/// <summary>A canned answer: status, JSON body and an optional <c>Retry-After</c> header.</summary>
internal sealed record Reply(int Status, string Body = "{}", string? RetryAfter = null);

/// <summary>One request the stub received, and the status it was answered with.</summary>
internal sealed record Received(string Method, string PathAndQuery, string Body, IReadOnlyDictionary<string, string> Headers, int Status)
{
    public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;
}

/// <summary>
/// A stand-in for both CDP hosts, the regional Guest REST API and the Edge proxy: a real HTTP server (Kestrel on a free
/// local port; WireMock.Net is not allowed by ADR-0008). Rules match on method and path-and-query; a rule's replies are
/// served in order and the last one repeats; the first matching rule wins; anything else gets 404 with CDP's
/// not-found body. The bodies follow the Guest REST API v2.1 OpenAPI document and responses recorded from the demo
/// tenant on 2026-12-03 (guest list, guest not found), with refs and the client key replaced.
/// </summary>
internal sealed class CdpStub : IAsyncDisposable
{
    public const string ClientKey = "test-client-key";
    public const string ApiToken = "test-api-token";
    public const string GuestRef = "f7aabbca-1c1b-4fc2-be72-3e16294a4f03";

    /// <summary>CDP's 404 body for an unknown guest (recorded shape).</summary>
    public const string GuestNotFound = """
        {"status":404,"code":404,"message":"The specified resource does not exist.","developerMessage":"Guest with ref f7aabbca-1c1b-4fc2-be72-3e16294a4f03 for client key test-client-key was not found","moreInfo":"Contact Sitecore support here: https://support.sitecore.com"}
        """;

    private readonly List<(string Method, Func<string, bool> Path, Queue<Reply> Replies)> _rules = [];
    private readonly List<Received> _received = [];
    private readonly Lock _lock = new();
    private WebApplication? _app;

    public string Url { get; private set; } = string.Empty;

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

    public async Task StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        _app = builder.Build();
        _app.Run(HandleAsync);
        await _app.StartAsync(TestContext.Current.CancellationToken);
        Url = _app.Urls.First();
    }

    /// <summary>Answers <paramref name="method"/> requests whose path-and-query equals <paramref name="pathAndQuery"/>.</summary>
    public void On(string method, string pathAndQuery, params Reply[] replies) => On(method, p => p == pathAndQuery, replies);

    public void On(string method, Func<string, bool> path, params Reply[] replies)
    {
        lock (_lock)
        {
            _rules.Add((method, path, new Queue<Reply>(replies)));
        }
    }

    /// <summary>The client as a host registers it, pointed at the stub, with fast retries.</summary>
    public (ICdpClient Client, ServiceProvider Services) Build(IDictionary<string, string?>? overrides = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["Cdp:BaseUrl"] = Url,
            ["Cdp:ClientKey"] = ClientKey,
            ["Cdp:ApiToken"] = ApiToken,
            ["Cdp:Retry:BaseDelay"] = "00:00:00.010",
            ["Cdp:Retry:MaxDelay"] = "00:00:00.050",
            ["Cdp:Retry:MaxAttempts"] = "3",
            ["Cdp:RequestsPerSecond"] = "1000",
            ["Cdp:Events:EdgeUrl"] = Url,
            ["Cdp:Events:ContextId"] = "ctx-123",
            ["Cdp:Events:SiteId"] = "skywings",
        };
        foreach (var (key, value) in overrides ?? new Dictionary<string, string?>())
        {
            values[key] = value;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection().AddLogging().AddSitecoreCdp(configuration).BuildServiceProvider();
        return (services.GetRequiredService<ICdpClient>(), services);
    }

    public static string ExpectedAuthorization => "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{ClientKey}:{ApiToken}"));

    private async Task HandleAsync(HttpContext context)
    {
        using var reader = new StreamReader(context.Request.Body);
        var body = await reader.ReadToEndAsync(context.RequestAborted);
        var headers = context.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        var path = context.Request.Path + context.Request.QueryString;

        Reply reply;
        lock (_lock)
        {
            var rule = _rules.FirstOrDefault(r => r.Method == context.Request.Method && r.Path(path));
            reply = rule.Replies is null ? new Reply(404, GuestNotFound)
                : rule.Replies.Count > 1 ? rule.Replies.Dequeue()
                : rule.Replies.Peek();
            _received.Add(new Received(context.Request.Method, path, body, headers, reply.Status));
        }

        context.Response.StatusCode = reply.Status;
        context.Response.ContentType = "application/json";
        if (reply.RetryAfter is not null)
        {
            context.Response.Headers.RetryAfter = reply.RetryAfter;
        }

        await context.Response.WriteAsync(reply.Body, context.RequestAborted);
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }
    }
}
