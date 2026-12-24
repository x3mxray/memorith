using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Memorith.Core.Access;
using Memorith.Core.Guests;
using Memorith.Infrastructure.Insights;
using Memorith.Infrastructure.Persistence;
using Memorith.IntegrationTests.Api;
using Memorith.IntegrationTests.Persistence;
using Memorith.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Shouldly;

namespace Memorith.IntegrationTests.Insights;

/// <summary>
/// <c>GET /v1/insights/segments</c> and <c>/trend</c> (T4d.9) on the real API, and the Memorith MCP server's tools over
/// it. Memberships are seeded straight into <c>trait_membership</c> with controlled times; the minimum group size is 3.
/// </summary>
public class InsightsApiTests(PostgresFixture postgres)
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, string?> Settings => new()
    {
        ["Vertical:Pack"] = "travel",
        ["Insights:MinGroupSize"] = "3",
    };

    [Fact]
    public async Task Groups_below_the_minimum_are_never_returned()
    {
        await using var host = await ApiTestHost.StartAsync(postgres, Settings);
        var (tenantId, key) = await host.CreateTenantWithKeyAsync("insights", ApiScopes.InsightsRead);
        await SeedDemoAsync(host, tenantId);

        using var client = host.ClientWithKey(key);
        using var response = await client.GetAsync(new Uri("/v1/insights/segments?since=7d", UriKind.Relative), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync(Ct);
        var result = JsonSerializer.Deserialize<SegmentsResult>(body, Web)!;

        result.MinGroupSize.ShouldBe(3);
        result.Traits.ShouldContain("travelParty");
        result.Traits.ShouldNotContain("lastMemoryUpdate");
        result.Segments.Select(s => (s.Trait, s.Value, s.Count, s.PreviousCount, s.Change, s.IsNew)).ShouldBe(
        [
            ("travelParty", "friends", 5, null, null, true),
            ("travelParty", "family", 4, 3, 1, false),
        ]);

        // Two couples now and a solo traveller who left: never in the answer, in any form.
        body.ShouldNotContain("couple");
        body.ShouldNotContain("solo");
        foreach (var segment in result.Segments)
        {
            segment.Count.ShouldBeGreaterThanOrEqualTo(result.MinGroupSize);
            (segment.PreviousCount ?? int.MaxValue).ShouldBeGreaterThanOrEqualTo(result.MinGroupSize);
        }

        body.ShouldNotContain(tenantId.ToString());
    }

    [Fact]
    public async Task The_trend_hides_the_days_a_segment_was_below_the_minimum()
    {
        await using var host = await ApiTestHost.StartAsync(postgres, Settings);
        var (tenantId, key) = await host.CreateTenantWithKeyAsync("insights-trend", ApiScopes.InsightsRead);
        await SeedDemoAsync(host, tenantId);

        using var client = host.ClientWithKey(key);
        var trend = await client.GetFromJsonAsync<TrendResult>(new Uri("/v1/insights/trend?trait=TravelParty&value=Friends&since=7d", UriKind.Relative), Ct);

        trend.ShouldNotBeNull();
        (trend.Trait, trend.Value).ShouldBe(("travelParty", "friends"));
        trend.Points.Count.ShouldBe(8, "the start, six days after it, and now");
        trend.Points[0].Count.ShouldBeNull("one friend group a week ago is below the minimum");
        trend.Points[^1].Count.ShouldBe(5);
        trend.Points.Select(p => p.Count ?? 0).ShouldBeInOrder(SortDirection.Ascending);
    }

    [Fact]
    public async Task Bad_requests_and_missing_scopes_are_refused()
    {
        await using var host = await ApiTestHost.StartAsync(postgres, Settings);
        var (tenantId, key) = await host.CreateTenantWithKeyAsync("insights-refused", ApiScopes.InsightsRead);
        var otherKey = await host.AddKeyAsync(new Core.Tenancy.Tenant(tenantId, "insights-refused", DateTimeOffset.UtcNow), [ApiScopes.MemoryRead], DateTimeOffset.UtcNow);

        using var client = host.ClientWithKey(key);
        (await client.GetAsync(new Uri("/v1/insights/segments?trait=shoeSize", UriKind.Relative), Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await client.GetAsync(new Uri("/v1/insights/segments?since=200d", UriKind.Relative), Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await client.GetAsync(new Uri("/v1/insights/trend?trait=travelParty", UriKind.Relative), Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        using var memoryOnly = host.ClientWithKey(otherKey);
        (await memoryOnly.GetAsync(new Uri("/v1/insights/segments", UriKind.Relative), Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        using var anonymous = host.ClientWithKey(null);
        (await anonymous.GetAsync(new Uri("/v1/insights/segments", UriKind.Relative), Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Another_tenants_guests_and_synthetic_guests_never_count()
    {
        await using var host = await ApiTestHost.StartAsync(postgres, Settings);
        var (tenantId, key) = await host.CreateTenantWithKeyAsync("insights-own", ApiScopes.InsightsRead);
        var (otherTenant, _) = await host.CreateTenantWithKeyAsync("insights-other", ApiScopes.InsightsRead);
        var now = DateTimeOffset.UtcNow;
        await SeedAsync(host, tenantId, "travelParty", "family", 2, now.AddDays(-1));
        await SeedAsync(host, tenantId, "travelParty", "family", 5, now.AddDays(-1), synthetic: true);
        await SeedAsync(host, otherTenant, "travelParty", "family", 5, now.AddDays(-1));

        using var client = host.ClientWithKey(key);
        var result = await client.GetFromJsonAsync<SegmentsResult>(new Uri("/v1/insights/segments", UriKind.Relative), Ct);

        result!.Segments.ShouldBeEmpty("two real guests of this tenant are below the minimum of 3");
    }

    [Fact]
    public async Task The_mcp_server_lists_its_tools_and_answers_from_the_api()
    {
        await using var host = await ApiTestHost.StartAsync(postgres, Settings);
        var (tenantId, key) = await host.CreateTenantWithKeyAsync("insights-mcp", ApiScopes.InsightsRead);
        await SeedDemoAsync(host, tenantId);
        await using var mcp = await McpTestServer.StartAsync(host.ClientWithKey(key));

        var tools = await mcp.Client.ListToolsAsync(cancellationToken: Ct);
        tools.Select(t => t.Name).ShouldBe(["list_memory_segments", "segment_trend"], ignoreOrder: true);
        tools.ShouldAllBe(t => t.ProtocolTool.Annotations!.ReadOnlyHint == true);

        var segments = await mcp.Client.CallToolAsync("list_memory_segments", new Dictionary<string, object?> { ["since"] = "7d" }, cancellationToken: Ct);
        segments.IsError.ShouldNotBe(true);
        var text = segments.Content.OfType<TextContentBlock>().ShouldHaveSingleItem().Text;
        var result = JsonSerializer.Deserialize<SegmentsResult>(text, Web)!;
        result.Segments.First().Value.ShouldBe("friends");
        text.ShouldNotContain("couple");

        var trend = await mcp.Client.CallToolAsync("segment_trend", new Dictionary<string, object?> { ["trait"] = "travelParty", ["value"] = "friends" }, cancellationToken: Ct);
        JsonSerializer.Deserialize<TrendResult>(trend.Content.OfType<TextContentBlock>().Single().Text, Web)!.Points[^1].Count.ShouldBe(5);

        var refused = await mcp.Client.CallToolAsync("segment_trend", new Dictionary<string, object?> { ["trait"] = "shoeSize", ["value"] = "43" }, cancellationToken: Ct);
        refused.IsError.ShouldBe(true);
        refused.Content.OfType<TextContentBlock>().Single().Text.ShouldContain("Unknown trait");
    }

    /// <summary>
    /// The act-6 picture with a minimum of 3: friends grew from one guest a week ago to five (one joined each day), family
    /// from three to four, two couples (below the minimum), and a solo traveller who left four days ago.
    /// </summary>
    private static async Task SeedDemoAsync(ApiTestHost host, Guid tenantId)
    {
        var now = DateTimeOffset.UtcNow;
        await SeedAsync(host, tenantId, "travelParty", "friends", 1, now.AddDays(-10));
        for (var day = 6; day >= 3; day--)
        {
            await SeedAsync(host, tenantId, "travelParty", "friends", 1, now.AddDays(-day).AddHours(-1));
        }

        await SeedAsync(host, tenantId, "travelParty", "family", 3, now.AddDays(-20));
        await SeedAsync(host, tenantId, "travelParty", "family", 1, now.AddDays(-2));
        await SeedAsync(host, tenantId, "travelParty", "couple", 2, now.AddDays(-20));
        await SeedAsync(host, tenantId, "travelParty", "solo", 3, now.AddDays(-20), until: now.AddDays(-4));
    }

    private static async Task SeedAsync(ApiTestHost host, Guid tenantId, string trait, string value, int guests, DateTimeOffset from, DateTimeOffset? until = null, bool synthetic = false)
    {
        await using var scope = PostgresFixture.CreateScope(host.Services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        for (var i = 0; i < guests; i++)
        {
            var guest = new Guest(Guid.CreateVersion7(), tenantId, from, synthetic);
            db.Guests.Add(guest);
            var membership = new TraitMembershipPeriod(Guid.CreateVersion7(), tenantId, guest.Id, trait, value, from);
            if (until is { } end)
            {
                membership.Close(end);
            }

            db.TraitMemberships.Add(membership);
        }

        await db.SaveChangesAsync(Ct);
    }
}

/// <summary>The Memorith MCP server's tools in-process, over a pair of pipes, with an MCP client on the other end.</summary>
internal sealed class McpTestServer : IAsyncDisposable
{
    private readonly IHost _host;

    private McpTestServer(IHost host, McpClient client)
    {
        _host = host;
        Client = client;
    }

    public McpClient Client { get; }

    public static async Task<McpTestServer> StartAsync(HttpClient api)
    {
        var clientToServer = new Pipe();
        var serverToClient = new Pipe();
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddSingleton(new MemorithInsightsClient(api));
        builder.Services.AddMcpServer(MemorithMcpServer.Configure)
            .WithStreamServerTransport(clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream())
            .WithTools<MemorySegmentTools>();
        var host = builder.Build();
        await host.StartAsync(TestContext.Current.CancellationToken);

        var transport = new StreamClientTransport(clientToServer.Writer.AsStream(), serverToClient.Reader.AsStream(), NullLoggerFactory.Instance);
        var client = await McpClient.CreateAsync(transport, cancellationToken: TestContext.Current.CancellationToken);
        client.ServerInfo.ShouldNotBeNull().Name.ShouldBe(MemorithMcpServer.Name);
        return new McpTestServer(host, client);
    }

    public async ValueTask DisposeAsync()
    {
        await Client.DisposeAsync();
        await _host.StopAsync(CancellationToken.None);
        _host.Dispose();
    }
}
