using System.Net;
using System.Text.Json;
using Memorith.Core.Guests;
using Memorith.Core.Memory;
using Memorith.Infrastructure.Messaging;
using Memorith.Infrastructure.Persistence;
using Memorith.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shouldly;

namespace Memorith.IntegrationTests.Scenarios;

/// <summary>
/// GDPR erasure end to end (T5.1, architecture §13, diagram 18): the demo persona builds up data in every table on two
/// devices (views, a chat turn, a login on each, so one guest is merged into the other, a cached ranking, CDP traits),
/// then <c>POST /v1/guests/{guestRef}/erase</c>. Afterwards a scan of every table in every schema finds none of her
/// identifiers, texts or facts, and her guest ids only in the tombstone (<c>guest</c>, <c>erasure_request</c>), the
/// append-only <c>admin_access_log</c> and Wolverine's message tables (message bodies carry ids, never PII).
/// </summary>
[Collection(SerialCollection.Name)]
public sealed class ErasureScenarioTests(PostgresFixture postgres)
{
    private const string Settings = "travel/appsettings.travel.json";

    /// <summary>Where a guest id may stay after erasure: the tombstone, the access log, and Wolverine's envelopes.</summary>
    private static readonly string[] GuestIdAllowedIn = ["public.guest", "public.erasure_request", "public.admin_access_log", $"{MessagingOptions.Schema}.*"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task After_erasure_no_table_holds_the_guests_personal_data_and_cdp_was_cleared()
    {
        await using var host = await ScenarioTestHost.StartAsync(postgres, Settings);
        var anna = Persona.Load("travel", "anna-dxb");
        var phone = anna.OnSecondDevice();

        await host.ViewAsync(anna, "dst-bali", "dst-maldives");
        await host.PlayAsync(anna, anna.Act(2));
        var laptop = await host.LoginAsync(anna);
        await host.ViewAsync(phone, "dst-zanzibar");
        var phoneGuest = (await host.GuestIdAsync(phone.GuestRef)).ShouldNotBeNull();
        (await host.LoginAsync(phone)).ShouldBe(laptop, "the phone's visitor is merged into her guest");
        // A ranking in the session cache: computed by this read, or already written by the warm-up of the phone's session
        // (which one wins is timing); the scan below checks that the cache holds it either way.
        (await host.RecommendAsync(anna, "home-destinations")).Source.ShouldBeOneOf("computed", "cache");

        // What must disappear, each checked to be present first, so the scan can't pass by looking for the wrong text.
        var identities = await IdentityValuesAsync(host, laptop);
        identities.ShouldContain(anna.GuestRef);
        identities.ShouldContain(phone.GuestRef);
        var facts = (await host.FactsAsync(anna.GuestRef)).Where(f => f.Status == FactStatus.Active).ToList();
        facts.ShouldNotBeEmpty();
        var personal = identities
            .Concat(facts.Select(f => f.Text))
            .Append(anna.SessionId)
            .Append(phone.SessionId)
            .Append(Sentence(anna.Act(2).Text))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var guestIds = new[] { laptop, phoneGuest }.SelectMany(id => new[] { id.ToString("D"), id.ToString("N") }).ToList();
        var before = await ScanAsync(host, [.. personal, .. guestIds]);
        foreach (var needle in personal.Concat(guestIds))
        {
            before.ShouldContain(hit => hit.Needle == needle, $"'{needle}' is stored somewhere before the erasure");
        }

        before.ShouldContain(hit => hit.Table == "public.cache_entry", "the cached ranking is keyed by her guest id");

        // Erase through the phone's browser id: it resolves to her merged guest.
        var erasure = await host.EraseAsync(phone.GuestRef);
        erasure.Status.ShouldBe("pending");
        var done = await host.WaitForErasureAsync(erasure, e => e.Status == "completed");
        done.Cdp.ShouldBe("cleared");
        done.CompletedAt.ShouldNotBeNull();

        var after = await ScanAsync(host, [.. personal, .. guestIds]);
        after.Where(hit => personal.Contains(hit.Needle)).ShouldBeEmpty("no identifier, text or fact survives anywhere");
        after.Where(hit => !GuestIdAllowedIn.Any(allowed => Matches(allowed, hit.Table))).ShouldBeEmpty("guest ids only in the tombstone and the logs");

        // The CDP delete: an empty snapshot naming every synced key, to each browser id she was known by.
        var clears = host.Sink.Writes.Where(w => w.GuestId == laptop && w.Traits.Count == 0).ToList();
        clears.Select(w => w.Target.BrowserId).ShouldBe([anna.GuestRef, phone.GuestRef], ignoreOrder: true);
        clears.ShouldAllBe(w => w.RemovedKeys.Contains("memoryTravelParty") && w.RemovedKeys.Contains("memoryDiet"));

        // The tombstone: both guest rows erased, the request completed with counts and no PII.
        var tombstone = await host.ErasureRequestAsync(erasure.ErasureId);
        tombstone.GuestId.ShouldBe(laptop);
        tombstone.RequestedBy.ShouldStartWith("api/");
        tombstone.Cdp.ShouldBe(ErasureCdpOutcome.Cleared);
        using (var counts = JsonDocument.Parse(tombstone.Deleted))
        {
            counts.RootElement.GetProperty("memory_fact").GetInt32().ShouldBeGreaterThan(0);
            counts.RootElement.GetProperty("signal").GetInt32().ShouldBeGreaterThan(0);
            counts.RootElement.GetProperty("identity_link").GetInt32().ShouldBe(identities.Count);
            counts.RootElement.GetProperty("cache_entry").GetInt32().ShouldBeGreaterThan(0);
            counts.RootElement.GetProperty("trait_membership").GetInt32().ShouldBeGreaterThan(0, "her segments (Insights) went with her");
        }

        (await GuestStatusesAsync(host, laptop, phoneGuest)).ShouldBe([GuestStatus.Erased, GuestStatus.Erased]);

        // Nothing resolves to her any more; a new visit is a new, empty guest.
        using (var facts404 = await host.Client.GetAsync($"/v1/guests/{anna.GuestRef}/facts", Ct))
        {
            facts404.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }

        using (var again = await host.Client.PostAsync($"/v1/guests/{anna.GuestRef}/erase", null, Ct))
        {
            again.StatusCode.ShouldBe(HttpStatusCode.NotFound, "the reference is gone with her identities");
        }

        await host.ViewAsync(anna, "dst-lisbon");
        var fresh = (await host.GuestIdAsync(anna.GuestRef)).ShouldNotBeNull();
        fresh.ShouldNotBe(laptop);
        (await host.FactsAsync(anna.GuestRef)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_cdp_failure_keeps_the_data_until_a_retry_clears_cdp()
    {
        await using var host = await ScenarioTestHost.StartAsync(postgres, Settings);
        var anna = Persona.Load("travel", "anna-dxb");
        await host.PlayAsync(anna, anna.Act(2));
        var guestId = (await host.GuestIdAsync(anna.GuestRef)).ShouldNotBeNull();
        host.Sink.FailNext(1);

        var erasure = await host.EraseAsync(anna.GuestRef);
        var done = await host.WaitForErasureAsync(erasure, e => e.Status == "completed");

        done.Cdp.ShouldBe("cleared", "the erasure timer published it again after the backoff");
        var tombstone = await host.ErasureRequestAsync(erasure.ErasureId);
        tombstone.Attempts.ShouldBe(1);
        tombstone.LastError.ShouldBe("event: HttpRequestException", "the sink and the exception type, never CDP's message");
        host.Sink.Writes.Count(w => w.GuestId == guestId && w.Traits.Count == 0).ShouldBe(2, "the failed attempt and the retry");
        (await GuestStatusesAsync(host, guestId)).ShouldBe([GuestStatus.Erased]);
    }

    [Fact]
    public async Task When_cdp_keeps_failing_the_data_is_erased_anyway_and_cdp_is_recorded_as_failed()
    {
        await using var host = await ScenarioTestHost.StartAsync(postgres, Settings, new Dictionary<string, string?> { ["Erasure:Cdp:MaxAttempts"] = "2" });
        var anna = Persona.Load("travel", "anna-dxb");
        await host.PlayAsync(anna, anna.Act(2));
        var guestId = (await host.GuestIdAsync(anna.GuestRef)).ShouldNotBeNull();
        host.Sink.FailNext(10);

        var erasure = await host.EraseAsync(anna.GuestRef);
        var done = await host.WaitForErasureAsync(erasure, e => e.Status == "completed");

        done.Cdp.ShouldBe("failed");
        (await host.ErasureRequestAsync(erasure.ErasureId)).Attempts.ShouldBe(2);
        (await GuestStatusesAsync(host, guestId)).ShouldBe([GuestStatus.Erased]);
        (await ScanAsync(host, [anna.GuestRef])).ShouldBeEmpty("Memorith's data does not wait for CDP forever");
    }

    /// <summary>The first sentence of a chat turn (whole sentences are stored verbatim in the signal payload).</summary>
    private static string Sentence(string text)
    {
        var end = text.IndexOfAny(['.', '!', '?']);
        var sentence = end > 0 ? text[..end] : text;
        return sentence.Length <= 40 ? sentence : sentence[..40];
    }

    private static bool Matches(string allowed, string table) =>
        allowed.EndsWith(".*", StringComparison.Ordinal) ? table.StartsWith(allowed[..^1], StringComparison.Ordinal) : allowed == table;

    private static async Task<List<string>> IdentityValuesAsync(ScenarioTestHost host, Guid guestId)
    {
        await using var scope = PostgresFixture.CreateScope(host.Workers.Services, host.TenantId);
        return await scope.ServiceProvider.GetRequiredService<MemorithDbContext>().IdentityLinks.AsNoTracking()
            .Where(l => l.GuestId == guestId).Select(l => l.Value).ToListAsync(Ct);
    }

    private static async Task<List<GuestStatus>> GuestStatusesAsync(ScenarioTestHost host, params Guid[] guestIds)
    {
        await using var scope = PostgresFixture.CreateScope(host.Workers.Services, host.TenantId);
        var statuses = await scope.ServiceProvider.GetRequiredService<MemorithDbContext>().Guests.AsNoTracking()
            .Where(g => guestIds.Contains(g.Id)).ToDictionaryAsync(g => g.Id, g => g.Status, Ct);
        return [.. guestIds.Select(id => statuses[id])];
    }

    /// <summary>
    /// Every row of every table in every schema (except <c>admin_identity</c>, staff accounts) that contains one of
    /// <paramref name="needles"/>: in the row as text (case-insensitively), and in each <c>bytea</c> column as UTF-8
    /// (Wolverine's message bodies).
    /// </summary>
    private static async Task<List<(string Table, string Needle)>> ScanAsync(ScenarioTestHost host, IReadOnlyCollection<string> needles)
    {
        await using var connection = new NpgsqlConnection(host.Api.ConnectionString);
        await connection.OpenAsync(Ct);

        var tables = new List<(string Schema, string Name, List<string> Bytea)>();
        await using (var list = new NpgsqlCommand("""
            SELECT t.table_schema, t.table_name,
                   coalesce(array_agg(c.column_name::text) FILTER (WHERE c.data_type = 'bytea'), '{}')
            FROM information_schema.tables t
            JOIN information_schema.columns c ON c.table_schema = t.table_schema AND c.table_name = t.table_name
            WHERE t.table_type = 'BASE TABLE' AND t.table_schema NOT IN ('pg_catalog', 'information_schema', 'admin_identity')
            GROUP BY t.table_schema, t.table_name
            """, connection))
        {
            await using var reader = await list.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
            {
                tables.Add((reader.GetString(0), reader.GetString(1), [.. reader.GetFieldValue<string[]>(2)]));
            }
        }

        tables.Count.ShouldBeGreaterThan(15, "the scan sees the whole database");
        var hits = new List<(string, string)>();
        foreach (var (schema, name, bytea) in tables)
        {
            var conditions = new List<string> { "strpos(lower(t::text), lower(@needle)) > 0" };
            conditions.AddRange(bytea.Select(column => $"position(convert_to(@needle, 'UTF8') in t.\"{column}\") > 0"));
            foreach (var needle in needles)
            {
                await using var count = new NpgsqlCommand($"SELECT count(*) FROM \"{schema}\".\"{name}\" t WHERE {string.Join(" OR ", conditions)}", connection);
                count.Parameters.AddWithValue("needle", needle);
                if ((long)(await count.ExecuteScalarAsync(Ct))! > 0)
                {
                    hits.Add(($"{schema}.{name}", needle));
                }
            }
        }

        return hits;
    }
}
