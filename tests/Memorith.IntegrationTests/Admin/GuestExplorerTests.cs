using System.Net;
using System.Text.Json;
using Memorith.Admin.Guests;
using Memorith.Admin.Identity;
using Memorith.Core.Access;
using Memorith.Core.Guests;
using Memorith.Core.Memory;
using Memorith.Core.Tenancy;
using Memorith.Infrastructure.Messaging;
using Memorith.Infrastructure.Persistence;
using Memorith.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shouldly;

namespace Memorith.IntegrationTests.Admin;

/// <summary>
/// The guest explorer (T3b.3) and the access log (T3b.2) through the real Admin host: every opening of a guest's data
/// writes one <c>admin_access_log</c> row, a Viewer sees identifiers masked, and an Editor's add and delete go through
/// the write cycle (fact change, <c>fact_audit</c>, <c>MemoryChanged</c> in the outbox) after an <c>edit</c> row.
/// </summary>
public sealed class GuestExplorerTests(PostgresFixture postgres) : IAsyncLifetime
{
    private const string Password = "Correct-Horse-42";
    private const string BrowserId = "5f0c7a2e-browser-1d4e9b";
    private const string Email = "Jane.Doe@example.com";

    private AdminTestHost _host = default!;
    private Guid _tenantId;
    private Guid _guestId;
    private Guid _factId;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string GuestUrl => $"/guests/{_tenantId}/{_guestId}";

    public async ValueTask InitializeAsync()
    {
        _host = await AdminTestHost.StartAsync(postgres);
        await _host.CreateUserAsync("viewer", Password, AdminRoles.Viewer);
        await _host.CreateUserAsync("editor", Password, AdminRoles.Editor);
        await _host.CreateUserAsync("privacy", Password, AdminRoles.PrivacyOfficer);

        var now = DateTimeOffset.UtcNow;
        _tenantId = Guid.CreateVersion7(now);
        _guestId = Guid.CreateVersion7(now);
        await using (var scope = PostgresFixture.CreateScope(_host.Services, _tenantId))
        {
            var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
            db.Tenants.Add(new Tenant(_tenantId, "explorer-test", now));
            db.Guests.Add(new Guest(_guestId, _tenantId, now));
            db.IdentityLinks.Add(new IdentityLink(Guid.CreateVersion7(now), _tenantId, _guestId, IdentityKind.BrowserId, BrowserId, now));
            db.IdentityLinks.Add(new IdentityLink(Guid.CreateVersion7(now), _tenantId, _guestId, new IdentityKind("email"), EmailHash.Compute(Email), now));
            await db.SaveChangesAsync(Ct);
        }

        await using (var scope = PostgresFixture.CreateScope(_host.Services, _tenantId))
        {
            var writer = scope.ServiceProvider.GetRequiredService<IFactWriter>();
            var added = await writer.AddExplicitAsync(
                _tenantId,
                _guestId,
                new ExplicitFact(FactType.Preference, "seat", "prefers", "\"aisle\"", "Prefers aisle seats; call +44 20 7946 0958", 0.9, null),
                FactActors.System("test-seed"),
                Ct);
            _factId = added.Fact!.Id;
        }
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task A_viewer_opening_a_guest_page_writes_one_view_row_and_sees_masked_identifiers()
    {
        using var client = await SignedInAsync("viewer");

        var html = await GetPageAsync(client, GuestUrl);

        html.ShouldNotContain(BrowserId);
        html.ShouldNotContain(EmailHash.Compute(Email));
        html.ShouldContain("5f0c…9b");
        html.ShouldNotContain("+44 20 7946 0958");
        html.ShouldContain(PiiMasker.MaskedPhone);
        html.ShouldContain("aisle");
        html.ShouldNotContain("Add a fact");
        html.ShouldNotContain("name=\"DeleteFactId\"");

        var rows = await AccessLogAsync();
        var row = rows.ShouldHaveSingleItem();
        row.Action.ShouldBe(AdminAccessAction.View);
        row.GuestId.ShouldBe(_guestId);
        row.AdminUserName.ShouldBe("viewer");
        Detail(row, "view").ShouldBe("facts");
        Detail(row, "masked").ShouldBe("true");
    }

    [Fact]
    public async Task An_editor_sees_identifiers_unmasked_and_the_row_says_so()
    {
        using var client = await SignedInAsync("editor");

        var html = await GetPageAsync(client, GuestUrl);

        html.ShouldContain(BrowserId);
        html.ShouldContain("+44 20 7946 0958");
        html.ShouldContain("Add a fact");
        Detail((await AccessLogAsync()).ShouldHaveSingleItem(), "masked").ShouldBe("false");
    }

    [Theory]
    [InlineData("facts")]
    [InlineData("timeline")]
    [InlineData("provenance")]
    [InlineData("aggregates")]
    [InlineData("profile")]
    [InlineData("cdp")]
    public async Task Every_tab_load_is_logged_with_its_name(string tab)
    {
        using var client = await SignedInAsync("viewer");

        var html = await GetPageAsync(client, $"{GuestUrl}?tab={tab}");

        html.ShouldContain($"data-tab=\"{tab}\"");
        Detail((await AccessLogAsync()).ShouldHaveSingleItem(), "view").ShouldBe(tab);
    }

    [Fact]
    public async Task An_editor_adds_a_fact_through_the_write_cycle_and_both_logs_record_it()
    {
        using var client = await SignedInAsync("editor");
        var token = await AdminTestHost.AntiforgeryTokenAsync(client, GuestUrl);

        using var response = await client.PostAsync(new Uri(GuestUrl, UriKind.Relative), new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["_handler"] = "add-fact",
            ["__RequestVerificationToken"] = token,
            ["NewFact.Type"] = nameof(FactType.Preference),
            ["NewFact.Subject"] = "cuisine",
            ["NewFact.Predicate"] = "prefers",
            ["NewFact.Value"] = "thai",
            ["NewFact.Text"] = "Loves Thai food",
            ["NewFact.Confidence"] = "1",
        }), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        response.Headers.Location!.ToString().ShouldEndWith($"{GuestUrl}?tab=facts&done=added");

        await using var scope = PostgresFixture.CreateScope(_host.Services, _tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        var fact = await db.MemoryFacts.SingleAsync(f => f.GuestId == _guestId && f.Subject == "cuisine", Ct);
        fact.Status.ShouldBe(FactStatus.Active);
        fact.Source.ShouldBe(FactSource.Explicit);
        fact.Value.ShouldBe("\"thai\"");
        var audit = await db.FactAudits.SingleAsync(a => a.FactId == fact.Id, Ct);
        audit.Action.ShouldBe(FactAuditAction.Add);
        audit.Actor.ShouldBe("admin/editor");

        var edit = (await AccessLogAsync()).Where(r => r.Action == AdminAccessAction.Edit).ShouldHaveSingleItem();
        Detail(edit, "operation").ShouldBe("add_fact");
        Detail(edit, "subject").ShouldBe("cuisine");
        edit.Details.ShouldNotContain("thai");

        (await CountEnvelopesMentioningAsync(fact.Id)).ShouldBeGreaterThan(0, "MemoryChanged goes through the outbox");
    }

    [Fact]
    public async Task An_editor_deletes_a_fact_through_the_write_cycle()
    {
        using var client = await SignedInAsync("editor");
        var token = await AdminTestHost.AntiforgeryTokenAsync(client, GuestUrl);

        using var response = await client.PostAsync(new Uri(GuestUrl, UriKind.Relative), new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["_handler"] = "delete-fact",
            ["__RequestVerificationToken"] = token,
            ["DeleteFactId"] = _factId.ToString(),
        }), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        response.Headers.Location!.ToString().ShouldEndWith("done=deleted");

        await using var scope = PostgresFixture.CreateScope(_host.Services, _tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        (await db.MemoryFacts.SingleAsync(f => f.Id == _factId, Ct)).Status.ShouldBe(FactStatus.Erased);
        var delete = await db.FactAudits.SingleAsync(a => a.FactId == _factId && a.Action == FactAuditAction.Delete, Ct);
        delete.Actor.ShouldBe("admin/editor");

        var edit = (await AccessLogAsync()).Where(r => r.Action == AdminAccessAction.Edit).ShouldHaveSingleItem();
        Detail(edit, "operation").ShouldBe("delete_fact");
        Detail(edit, "factId").ShouldBe(_factId.ToString());
    }

    [Fact]
    public async Task A_viewer_cannot_change_facts_even_with_a_crafted_post()
    {
        using var client = await SignedInAsync("viewer");
        var token = await AdminTestHost.AntiforgeryTokenAsync(client, GuestUrl);

        using var response = await client.PostAsync(new Uri(GuestUrl, UriKind.Relative), new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["_handler"] = "delete-fact",
            ["__RequestVerificationToken"] = token,
            ["DeleteFactId"] = _factId.ToString(),
        }), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(Ct)).ShouldContain("needs the Editor role");
        await using var scope = PostgresFixture.CreateScope(_host.Services, _tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        (await db.MemoryFacts.SingleAsync(f => f.Id == _factId, Ct)).Status.ShouldBe(FactStatus.Active);
        (await AccessLogAsync()).ShouldNotContain(r => r.Action == AdminAccessAction.Edit);
    }

    [Fact]
    public async Task A_privacy_officer_starts_an_erasure_after_logging_it()
    {
        using var client = await SignedInAsync("privacy");
        (await GetPageAsync(client, GuestUrl)).ShouldContain("Erase guest");
        var token = await AdminTestHost.AntiforgeryTokenAsync(client, GuestUrl);

        using var response = await PostEraseAsync(client, token, confirmed: true);

        response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        response.Headers.Location!.ToString().ShouldEndWith("done=erasure_requested");

        await using var scope = PostgresFixture.CreateScope(_host.Services, _tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        (await db.Guests.AsNoTracking().SingleAsync(g => g.Id == _guestId, Ct)).Status.ShouldBe(GuestStatus.Erasing);
        var request = await db.ErasureRequests.AsNoTracking().SingleAsync(Ct);
        (request.GuestId, request.RequestedBy, request.Status).ShouldBe((_guestId, "admin/privacy", ErasureStatus.Pending));
        (await CountEnvelopesMentioningAsync(request.Id)).ShouldBe(1, "GuestErased goes through the outbox");

        var erase = (await AccessLogAsync()).Where(r => r.Action == AdminAccessAction.Erase).ShouldHaveSingleItem();
        erase.GuestId.ShouldBe(_guestId);
        Detail(erase, "operation").ShouldBe("erase_guest");
        erase.At.ShouldBeLessThanOrEqualTo(request.RequestedAt, "logged before the erasure starts");

        // The page no longer offers the button; the guest is shown as being erased.
        var page = await GetPageAsync(client, GuestUrl);
        page.ShouldNotContain("Erase now");
        page.ShouldContain("erasing");
    }

    [Fact]
    public async Task Only_a_privacy_officer_can_erase_and_only_after_confirming()
    {
        using var editor = await SignedInAsync("editor");
        (await GetPageAsync(editor, GuestUrl)).ShouldNotContain("Erase guest");
        using (var crafted = await PostEraseAsync(editor, await AdminTestHost.AntiforgeryTokenAsync(editor, GuestUrl), confirmed: true))
        {
            crafted.StatusCode.ShouldBe(HttpStatusCode.OK);
            (await crafted.Content.ReadAsStringAsync(Ct)).ShouldContain("needs the PrivacyOfficer role");
        }

        using var privacy = await SignedInAsync("privacy");
        using (var unconfirmed = await PostEraseAsync(privacy, await AdminTestHost.AntiforgeryTokenAsync(privacy, GuestUrl), confirmed: false))
        {
            unconfirmed.StatusCode.ShouldBe(HttpStatusCode.OK);
            (await unconfirmed.Content.ReadAsStringAsync(Ct)).ShouldContain("Tick the confirmation");
        }

        await using var scope = PostgresFixture.CreateScope(_host.Services, _tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        (await db.Guests.AsNoTracking().SingleAsync(g => g.Id == _guestId, Ct)).Status.ShouldBe(GuestStatus.Active);
        (await db.ErasureRequests.AsNoTracking().AnyAsync(Ct)).ShouldBeFalse();
        (await AccessLogAsync()).ShouldNotContain(r => r.Action == AdminAccessAction.Erase);
    }

    [Fact]
    public async Task Searching_by_email_hashes_it_and_opens_the_guest()
    {
        using var client = await SignedInAsync("viewer");
        var searchUrl = $"/guests?tenant={_tenantId}";
        var token = await AdminTestHost.AntiforgeryTokenAsync(client, searchUrl);

        using var response = await client.PostAsync(new Uri(searchUrl, UriKind.Relative), new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["_handler"] = "guest-search",
            ["__RequestVerificationToken"] = token,
            ["Input.Kind"] = "email",
            ["Input.Value"] = "  jane.doe@EXAMPLE.com ",
        }), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        response.Headers.Location!.ToString().ShouldEndWith(GuestUrl);
        (await AccessLogAsync()).ShouldBeEmpty("a search alone shows no guest data");
    }

    [Fact]
    public async Task An_unknown_guest_is_404_and_nothing_is_logged()
    {
        using var client = await SignedInAsync("viewer");

        using var response = await client.GetAsync(new Uri($"/guests/{_tenantId}/{Guid.NewGuid()}", UriKind.Relative), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await AccessLogAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task The_inspector_is_not_prerendered_so_the_page_request_alone_shows_and_logs_nothing()
    {
        using var client = await SignedInAsync("viewer");

        var html = await GetPageAsync(client, $"/inspector/{_tenantId}/{_guestId}");

        html.ShouldNotContain("aisle", customMessage: "guest data reaches the inspector only through its circuit");
        (await AccessLogAsync()).ShouldBeEmpty("the circuit logs the opening; a prerender would log a second row");
    }

    [Fact]
    public async Task The_inspector_reads_changes_since_a_time_and_follows_the_latest_real_guest()
    {
        var inspector = _host.Services.GetRequiredService<IMemoryInspectorSource>();

        var change = (await inspector.GetChangesAsync(_tenantId, _guestId, since: null, max: 10, Ct)).ShouldHaveSingleItem();
        change.Action.ShouldBe("add");
        change.Actor.ShouldBe("system/test-seed");
        change.Fact.Id.ShouldBe(_factId);
        change.Fact.Subject.ShouldBe("seat");
        (await inspector.GetChangesAsync(_tenantId, _guestId, change.At, 10, Ct)).ShouldHaveSingleItem();
        (await inspector.GetChangesAsync(_tenantId, _guestId, change.At.AddMilliseconds(1), 10, Ct)).ShouldBeEmpty();
        (await inspector.GetChangesAsync(Guid.NewGuid(), _guestId, since: null, 10, Ct)).ShouldBeEmpty("another tenant sees nothing");

        // Seen later than the seeded guest: a persona, a guest merged into the seeded one, and one real visitor.
        var later = DateTimeOffset.UtcNow.AddMinutes(1);
        var visitor = Guid.CreateVersion7(later);
        var merged = Guid.CreateVersion7(later);
        await using (var scope = PostgresFixture.CreateScope(_host.Services, _tenantId))
        {
            var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
            var persona = new Guest(Guid.CreateVersion7(later), _tenantId, later, isSynthetic: true);
            persona.MarkSeen(later.AddMinutes(3));
            var mergedGuest = new Guest(merged, _tenantId, later);
            mergedGuest.MarkSeen(later.AddMinutes(2));
            mergedGuest.MergeInto(_guestId);
            var visitorGuest = new Guest(visitor, _tenantId, later);
            visitorGuest.MarkSeen(later.AddMinutes(1));
            db.Guests.AddRange(persona, mergedGuest, visitorGuest);
            await db.SaveChangesAsync(Ct);
        }

        (await inspector.LatestGuestAsync(_tenantId, Ct)).ShouldBe(visitor);
        (await inspector.MergedIntoAsync(_tenantId, merged, Ct)).ShouldBe(_guestId);
        (await inspector.MergedIntoAsync(_tenantId, visitor, Ct)).ShouldBeNull();
        (await inspector.LatestGuestAsync(Guid.NewGuid(), Ct)).ShouldBeNull();
    }

    private Task<HttpResponseMessage> PostEraseAsync(HttpClient client, string token, bool confirmed)
    {
        var form = new Dictionary<string, string>
        {
            ["_handler"] = "erase-guest",
            ["__RequestVerificationToken"] = token,
        };
        if (confirmed)
        {
            form["EraseConfirmed"] = "true";
        }

        return client.PostAsync(new Uri(GuestUrl, UriKind.Relative), new FormUrlEncodedContent(form), Ct);
    }

    private async Task<HttpClient> SignedInAsync(string userName)
    {
        var client = _host.Browser();
        using var login = await AdminTestHost.PostLoginAsync(client, userName, Password);
        login.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        return client;
    }

    private static async Task<string> GetPageAsync(HttpClient client, string url)
    {
        using var response = await client.GetAsync(new Uri(url, UriKind.Relative), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, url);
        return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(Ct));
    }

    private async Task<List<AdminAccessLogEntry>> AccessLogAsync()
    {
        await using var scope = PostgresFixture.CreateScope(_host.Services, _tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        return await db.AdminAccessLog.AsNoTracking().OrderBy(r => r.At).ToListAsync(Ct);
    }

    private static string? Detail(AdminAccessLogEntry row, string name)
    {
        using var document = JsonDocument.Parse(row.Details);
        return document.RootElement.TryGetProperty(name, out var value)
            ? value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText()
            : null;
    }

    /// <summary>Wolverine envelopes (outbox or partition queues) whose body mentions <paramref name="id"/>.</summary>
    private async Task<long> CountEnvelopesMentioningAsync(Guid id)
    {
        await using var connection = new NpgsqlConnection(_host.ConnectionString);
        await connection.OpenAsync(Ct);
        var tables = new List<string>();
        await using (var list = new NpgsqlCommand(
            "SELECT table_name FROM information_schema.columns WHERE table_schema = @schema AND column_name = 'body'", connection))
        {
            list.Parameters.AddWithValue("schema", MessagingOptions.Schema);
            await using var reader = await list.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
            {
                tables.Add(reader.GetString(0));
            }
        }

        long total = 0;
        foreach (var table in tables)
        {
            await using var count = new NpgsqlCommand(
                $"SELECT count(*) FROM {MessagingOptions.Schema}.\"{table}\" WHERE position(convert_to(@id, 'UTF8') in body) > 0", connection);
            count.Parameters.AddWithValue("id", id.ToString());
            total += (long)(await count.ExecuteScalarAsync(Ct))!;
        }

        return total;
    }
}
