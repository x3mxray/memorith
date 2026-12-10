using System.Net;
using System.Text.RegularExpressions;
using Memorith.Admin.Commands;
using Memorith.Admin.Identity;
using Memorith.Core.Ai;
using Memorith.IntegrationTests.Caching;
using Memorith.IntegrationTests.Persistence;
using Memorith.TestKit;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Memorith.IntegrationTests.Admin;

/// <summary>
/// Memorith.Admin hosted in-process (the real Program: Identity, cookies, fallback policy, Blazor pages) on a fresh
/// database with both the Memorith and the admin identity migrations applied. The only replaced service is
/// <see cref="IAiRoleResolver"/>: models are the TestKit fakes, so adding a fact embeds without a real model call.
/// </summary>
public sealed partial class AdminTestHost : WebApplicationFactory<AdminUser>
{
    public const int MaxFailedAccessAttempts = 3;

    private readonly Dictionary<string, string?> _settings;

    private AdminTestHost(string connectionString)
    {
        ConnectionString = connectionString;
        _settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:memorith"] = connectionString,
            ["Cache:L2"] = "postgres",
            ["Messaging:Transport"] = "postgres",
            ["Messaging:Partitions"] = "4",
            ["Admin:Identity:Lockout:MaxFailedAccessAttempts"] = MaxFailedAccessAttempts.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
    }

    public string ConnectionString { get; }

    /// <summary>The fake model resolver Admin uses (deterministic embeddings).</summary>
    public FakeAiRoleResolver Ai { get; } = new();

    public static async Task<AdminTestHost> StartAsync(PostgresFixture postgres)
    {
        var connectionString = await CreateMigratedDatabaseAsync(postgres);
        var host = new AdminTestHost(connectionString);
        _ = host.Server;
        return host;
    }

    /// <summary>A fresh database with the Memorith migrations and the admin identity migrations applied.</summary>
    public static async Task<string> CreateMigratedDatabaseAsync(PostgresFixture postgres)
    {
        var connectionString = await CacheTestHost.CreateMigratedDatabaseAsync(postgres);
        var options = new DbContextOptionsBuilder<AdminIdentityDbContext>();
        AdminIdentityExtensions.ConfigureDbContext(options, connectionString);
        await using var db = new AdminIdentityDbContext(options.Options);
        await db.Database.MigrateAsync(TestContext.Current.CancellationToken);
        return connectionString;
    }

    public async Task CreateUserAsync(string userName, string password, params string[] roles)
    {
        var result = await SeedAdminCommand.SeedAsync(Services, userName, password, roles);
        result.Outcome.ShouldBe(SeedOutcome.Created, string.Join(" ", result.Errors));
    }

    /// <summary>A client that keeps cookies and does not follow redirects, so tests can assert them.</summary>
    public HttpClient Browser() =>
        CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });

    /// <summary>Posts the login form (with its antiforgery token) and returns the response.</summary>
    public static async Task<HttpResponseMessage> PostLoginAsync(HttpClient client, string userName, string password, string? returnUrl = null)
    {
        var url = returnUrl is null ? "/account/login" : $"/account/login?ReturnUrl={Uri.EscapeDataString(returnUrl)}";
        var token = await AntiforgeryTokenAsync(client, url);
        return await client.PostAsync(url, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["_handler"] = "login",
            ["__RequestVerificationToken"] = token,
            ["Input.UserName"] = userName,
            ["Input.Password"] = password,
        }), TestContext.Current.CancellationToken);
    }

    public static async Task<string> AntiforgeryTokenAsync(HttpClient client, string url)
    {
        using var page = await client.GetAsync(new Uri(url, UriKind.Relative), TestContext.Current.CancellationToken);
        page.StatusCode.ShouldBe(HttpStatusCode.OK, $"GET {url}");
        var html = await page.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var match = TokenPattern().Match(html);
        match.Success.ShouldBeTrue($"no antiforgery token on {url}");
        return WebUtility.HtmlDecode(match.Groups[1].Value);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.UseEnvironment("Testing");
        builder.ConfigureTestServices(services => services.AddSingleton<IAiRoleResolver>(Ai));
        foreach (var (key, value) in _settings)
        {
            builder.UseSetting(key, value);
        }
    }

    [GeneratedRegex("name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"")]
    private static partial Regex TokenPattern();
}
