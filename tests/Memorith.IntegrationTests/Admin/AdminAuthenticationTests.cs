using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using Memorith.Admin.Identity;
using Memorith.IntegrationTests.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Memorith.IntegrationTests.Admin;

public sealed class AdminAuthenticationTests(PostgresFixture postgres) : IAsyncLifetime
{
    private const string Password = "Correct-Horse-42";
    private AdminTestHost _host = default!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _host = await AdminTestHost.StartAsync(postgres);
        await _host.CreateUserAsync("admin", Password, AdminRoles.Admin);
        await _host.CreateUserAsync("viewer", Password, AdminRoles.Viewer);
        await _host.CreateUserAsync("editor", Password, AdminRoles.Editor);
        await _host.CreateUserAsync("roleless", Password, []);
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Theory]
    [InlineData("/")]
    [InlineData("/admin/users")]
    [InlineData("/account/two-factor")]
    public async Task Unauthenticated_requests_are_redirected_to_login(string path)
    {
        using var client = _host.Browser();

        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        response.Headers.Location!.ToString().ShouldContain($"/account/login?ReturnUrl={Uri.EscapeDataString(path)}");
    }

    [Theory]
    [InlineData("/account/login")]
    [InlineData("/account/access-denied")]
    [InlineData("/health/live")]
    [InlineData("/health/ready")]
    [InlineData("/app.css")]
    public async Task Login_health_and_static_assets_are_anonymous(string path)
    {
        using var client = _host.Browser();

        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Login_with_the_right_password_signs_in_and_returns_to_the_page()
    {
        using var client = _host.Browser();

        using var login = await AdminTestHost.PostLoginAsync(client, "admin", Password, returnUrl: "/admin/users");

        login.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        login.Headers.Location!.ToString().ShouldEndWith("/admin/users");
        login.Headers.GetValues("Set-Cookie").ShouldContain(c => c.StartsWith("memorith.admin=", StringComparison.Ordinal));

        using var home = await client.GetAsync(new Uri("/", UriKind.Relative), Ct);
        home.StatusCode.ShouldBe(HttpStatusCode.OK);
        var html = await home.Content.ReadAsStringAsync(Ct);
        html.ShouldContain("Signed in as <strong>admin</strong>");
    }

    [Fact]
    public async Task Login_never_redirects_off_site()
    {
        using var client = _host.Browser();

        using var login = await AdminTestHost.PostLoginAsync(client, "admin", Password, returnUrl: "https://evil.example/");

        login.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        login.Headers.Location!.ToString().ShouldNotContain("evil.example");
    }

    [Fact]
    public async Task Wrong_password_is_rejected_without_a_session()
    {
        using var client = _host.Browser();

        using var login = await AdminTestHost.PostLoginAsync(client, "editor", "Wrong-Password-1");

        login.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await login.Content.ReadAsStringAsync(Ct)).ShouldContain("Invalid user name or password.");
        using var home = await client.GetAsync(new Uri("/", UriKind.Relative), Ct);
        home.StatusCode.ShouldBe(HttpStatusCode.Redirect);
    }

    [Fact]
    public async Task Account_locks_after_the_configured_number_of_failures_and_then_refuses_the_right_password()
    {
        await _host.CreateUserAsync("lockme", Password, AdminRoles.Viewer);
        using var client = _host.Browser();

        for (var i = 0; i < AdminTestHost.MaxFailedAccessAttempts - 1; i++)
        {
            using var failed = await AdminTestHost.PostLoginAsync(client, "lockme", "Wrong-Password-1");
            (await failed.Content.ReadAsStringAsync(Ct)).ShouldContain("Invalid user name or password.");
        }

        using var last = await AdminTestHost.PostLoginAsync(client, "lockme", "Wrong-Password-1");
        (await last.Content.ReadAsStringAsync(Ct)).ShouldContain("locked");

        using var correct = await AdminTestHost.PostLoginAsync(client, "lockme", Password);
        correct.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await correct.Content.ReadAsStringAsync(Ct)).ShouldContain("locked");

        await using var scope = _host.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AdminUser>>();
        (await users.IsLockedOutAsync((await users.FindByNameAsync("lockme"))!)).ShouldBeTrue();
    }

    [Fact]
    public async Task Viewer_is_denied_an_admin_page_and_admin_is_allowed()
    {
        using var viewer = _host.Browser();
        (await AdminTestHost.PostLoginAsync(viewer, "viewer", Password)).StatusCode.ShouldBe(HttpStatusCode.Redirect);

        using var denied = await viewer.GetAsync(new Uri("/admin/users", UriKind.Relative), Ct);
        denied.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        denied.Headers.Location!.ToString().ShouldContain("/account/access-denied");

        using var home = await viewer.GetAsync(new Uri("/", UriKind.Relative), Ct);
        home.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await home.Content.ReadAsStringAsync(Ct)).ShouldNotContain("href=\"/admin/users\"");

        using var admin = _host.Browser();
        (await AdminTestHost.PostLoginAsync(admin, "admin", Password)).StatusCode.ShouldBe(HttpStatusCode.Redirect);
        using var allowed = await admin.GetAsync(new Uri("/admin/users", UriKind.Relative), Ct);
        allowed.StatusCode.ShouldBe(HttpStatusCode.OK);
        var html = await allowed.Content.ReadAsStringAsync(Ct);
        html.ShouldContain("Admin users");
        html.ShouldContain("viewer");
    }

    [Fact]
    public async Task Signed_in_user_without_a_staff_role_gets_access_denied()
    {
        using var client = _host.Browser();
        (await AdminTestHost.PostLoginAsync(client, "roleless", Password)).StatusCode.ShouldBe(HttpStatusCode.Redirect);

        using var response = await client.GetAsync(new Uri("/", UriKind.Relative), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        response.Headers.Location!.ToString().ShouldContain("/account/access-denied");
    }

    [Fact]
    public async Task Sign_out_ends_the_session()
    {
        using var client = _host.Browser();
        (await AdminTestHost.PostLoginAsync(client, "editor", Password)).StatusCode.ShouldBe(HttpStatusCode.Redirect);
        var token = await AdminTestHost.AntiforgeryTokenAsync(client, "/");

        using var logout = await client.PostAsync("/account/logout", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
        }), Ct);

        logout.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        logout.Headers.Location!.ToString().ShouldEndWith("/account/login");
        using var home = await client.GetAsync(new Uri("/", UriKind.Relative), Ct);
        home.StatusCode.ShouldBe(HttpStatusCode.Redirect);
    }

    [Fact]
    public async Task Sign_out_without_the_antiforgery_token_is_refused()
    {
        using var client = _host.Browser();
        (await AdminTestHost.PostLoginAsync(client, "editor", Password)).StatusCode.ShouldBe(HttpStatusCode.Redirect);

        using var logout = await client.PostAsync("/account/logout", new FormUrlEncodedContent([]), Ct);

        logout.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Two_factor_user_needs_a_valid_authenticator_code()
    {
        await _host.CreateUserAsync("totp", Password, AdminRoles.Editor);
        string key;
        await using (var scope = _host.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<AdminUser>>();
            var user = (await users.FindByNameAsync("totp"))!;
            await users.ResetAuthenticatorKeyAsync(user);
            await users.SetTwoFactorEnabledAsync(user, true);
            key = (await users.GetAuthenticatorKeyAsync(user))!;
        }

        using var client = _host.Browser();
        using var login = await AdminTestHost.PostLoginAsync(client, "totp", Password);
        login.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        login.Headers.Location!.ToString().ShouldContain("/account/login-2fa");

        // The password alone is not a session.
        using (var before = await client.GetAsync(new Uri("/", UriKind.Relative), Ct))
        {
            before.StatusCode.ShouldBe(HttpStatusCode.Redirect);
            before.Headers.Location!.ToString().ShouldContain("/account/login");
        }

        using var wrong = await PostTwoFactorAsync(client, "000000" == Totp(key) ? "111111" : "000000");
        wrong.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await wrong.Content.ReadAsStringAsync(Ct)).ShouldContain("Invalid code.");

        using var right = await PostTwoFactorAsync(client, Totp(key));
        right.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        using var home = await client.GetAsync(new Uri("/", UriKind.Relative), Ct);
        home.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private static async Task<HttpResponseMessage> PostTwoFactorAsync(HttpClient client, string code)
    {
        const string url = "/account/login-2fa?ReturnUrl=%2F";
        var token = await AdminTestHost.AntiforgeryTokenAsync(client, url);
        return await client.PostAsync(url, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["_handler"] = "login-2fa",
            ["__RequestVerificationToken"] = token,
            ["Input.Code"] = code,
            ["Input.UseRecoveryCode"] = "false",
        }), Ct);
    }

    /// <summary>RFC 6238 TOTP (SHA-1, 30 s, 6 digits), as an authenticator app computes it from the shared key.</summary>
    private static string Totp(string base32Key)
    {
        var step = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30;
        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, step);
        var hash = HMACSHA1.HashData(FromBase32(base32Key), counter);
        var offset = hash[^1] & 0x0F;
        var binary = ((hash[offset] & 0x7F) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];
        return (binary % 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static byte[] FromBase32(string text)
    {
        const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var bytes = new List<byte>();
        int buffer = 0, bits = 0;
        foreach (var c in text.TrimEnd('=').ToUpperInvariant())
        {
            buffer = (buffer << 5) | Alphabet.IndexOf(c, StringComparison.Ordinal);
            bits += 5;
            if (bits >= 8)
            {
                bytes.Add((byte)(buffer >> (bits - 8)));
                bits -= 8;
            }
        }

        return [.. bytes];
    }
}
