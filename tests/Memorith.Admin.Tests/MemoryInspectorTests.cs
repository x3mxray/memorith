using System.Security.Claims;
using Bunit;
using Memorith.Admin.Components.Guests;
using Memorith.Admin.Guests;
using Memorith.Admin.Identity;
using Memorith.Core.Access;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using static Memorith.Admin.Tests.GuestFixtures;

namespace Memorith.Admin.Tests;

/// <summary>
/// The Memory Inspector (T4d.7): a fact written after the page opened appears without a reload, and each opened guest
/// writes one access-log row however often the page polls. Polls every 20 ms here against an in-memory source.
/// </summary>
public sealed class MemoryInspectorTests : BunitContext
{
    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly Guid GuestId = Guid.NewGuid();
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    private readonly FakeSource _source = new();
    private readonly RecordingAudit _audit = new();

    public MemoryInspectorTests()
    {
        Services.AddSingleton<IAdminAudit>(_audit);
        Services.AddSingleton<IMemoryInspectorSource>(_source);
        Services.AddSingleton(Options.Create(new MemoryInspectorOptions { PollInterval = TimeSpan.FromMilliseconds(20) }));
        Services.AddSingleton(TimeProvider.System);
        Services.AddMetrics();
        Services.AddLogging();
        Services.AddSingleton<MemoryInspectorTelemetry>();
        _source.AddGuest(GuestId);
    }

    [Fact]
    public void A_fact_written_after_opening_appears_without_a_reload_and_the_opening_is_logged_once()
    {
        AsViewer();
        var seat = Fact();
        _source.Write(GuestId, "add", seat);

        var cut = Render<MemoryInspector>(p => p.Add(c => c.TenantId, TenantId).Add(c => c.GuestId, GuestId));

        cut.FindAll("ol.changes > li").Count.ShouldBe(1);
        cut.FindAll("ol.changes > li.fresh").ShouldBeEmpty("what was there at opening is not new");

        var diet = Fact(subject: "diet", value: "vegetarian", text: "My wife is vegetarian, call 0044 7700 900123", about: "companion", aboutRelation: "wife");
        _source.Write(GuestId, "add", diet);

        cut.WaitForAssertion(
            () =>
            {
                var changes = cut.FindAll("ol.changes > li");
                changes.Count.ShouldBe(2);
                changes[0].ClassList.ShouldContain("fresh");
                changes[0].TextContent.ShouldContain("vegetarian");
                changes[0].TextContent.ShouldContain("companion (wife)");
                changes[0].TextContent.ShouldContain(PiiMasker.MaskedPhone);
                changes[0].TextContent.ShouldNotContain("7700");
                cut.Find($"ul.inspector-facts > li[data-fact-id='{diet.Id}']").ClassList.ShouldContain("fresh");
                cut.Find(".stat-active-facts").TextContent.ShouldBe("2");
            },
            Wait);

        var polls = _source.ChangeReads;
        cut.WaitForAssertion(() => _source.ChangeReads.ShouldBeGreaterThan(polls + 3), Wait);

        var entry = _audit.Entries.ShouldHaveSingleItem();
        entry.Action.ShouldBe(AdminAccessAction.View);
        entry.GuestId.ShouldBe(GuestId);
        entry.Details["view"].ShouldBe(MemoryInspector.ViewName);
        entry.Details["masked"].ShouldBe(true);
    }

    [Fact]
    public void A_superseded_and_a_deleted_fact_are_shown_as_such()
    {
        AsViewer();
        var cut = Render<MemoryInspector>(p => p.Add(c => c.TenantId, TenantId).Add(c => c.GuestId, GuestId));
        cut.Markup.ShouldContain("No fact changes yet.");

        _source.Write(GuestId, "update", Fact(status: "superseded"));
        _source.Write(GuestId, "delete", Fact(subject: "budget", status: "erased"));

        cut.WaitForAssertion(
            () =>
            {
                var changes = cut.FindAll("ol.changes > li");
                changes.Count.ShouldBe(2);
                changes[0].ClassList.ShouldContain("change-delete");
                changes[0].QuerySelector(".badge")!.TextContent.ShouldBe("deleted");
                changes[1].QuerySelector(".badge")!.TextContent.ShouldBe("superseded");
            },
            Wait);
    }

    [Fact]
    public void An_editor_sees_the_text_unmasked()
    {
        AddAuthorization().SetAuthorized("editor").SetRoles(AdminRoles.Editor).SetPolicies(AdminPolicies.CanEdit);
        _source.Write(GuestId, "add", Fact(text: "Call me on 0044 7700 900123"));

        var cut = Render<MemoryInspector>(p => p.Add(c => c.TenantId, TenantId).Add(c => c.GuestId, GuestId));

        cut.Find("ol.changes > li").TextContent.ShouldContain("0044 7700 900123");
        _audit.Entries.ShouldHaveSingleItem().Details["masked"].ShouldBe(false);
    }

    [Fact]
    public void Following_the_latest_guest_opens_a_newer_guest_and_logs_each_guest_once()
    {
        AsViewer();
        _source.Latest = GuestId;
        var cut = Render<MemoryInspector>(p => p.Add(c => c.TenantId, TenantId));
        cut.Find(".inspector-mode").TextContent.ShouldContain("Following the latest guest");

        var newer = Guid.NewGuid();
        _source.AddGuest(newer);
        _source.Write(newer, "add", Fact(subject: "travel_party", predicate: "is", value: "family"));
        _source.Latest = newer;

        cut.WaitForAssertion(
            () =>
            {
                cut.Find("ol.changes > li").TextContent.ShouldContain("family");
                cut.Find("p.notice").TextContent.ShouldContain("A newer guest became active");
            },
            Wait);
        _audit.Entries.Select(e => e.GuestId).ShouldBe([GuestId, newer]);
    }

    [Fact]
    public void Following_the_latest_guest_waits_while_the_tenant_has_none()
    {
        AsViewer();

        var cut = Render<MemoryInspector>(p => p.Add(c => c.TenantId, TenantId));

        cut.Markup.ShouldContain("has no guests yet");
        _audit.Entries.ShouldBeEmpty();

        _source.Latest = GuestId;
        cut.WaitForAssertion(() => cut.Find("section.inspector-guest").TextContent.ShouldContain(GuestId.ToString("N")[..8]), Wait);
        _audit.Entries.ShouldHaveSingleItem();
    }

    [Fact]
    public void A_guest_reference_opens_its_guest_once_the_visitor_arrives()
    {
        AsViewer();
        Services.GetRequiredService<NavigationManager>().NavigateTo($"/inspector/{TenantId}?kind=browser_id&value=5f0c7a2e-1d4e-4b7a-9c1d-0e2f3a4b5c9b");

        var cut = Render<MemoryInspector>(p => p.Add(c => c.TenantId, TenantId));

        cut.Markup.ShouldContain("No guest with this browser_id yet");
        cut.Find(".inspector-mode").TextContent.ShouldBe("browser_id 5f0c…9b");

        _source.References["5f0c7a2e-1d4e-4b7a-9c1d-0e2f3a4b5c9b"] = GuestId;
        cut.WaitForAssertion(() => cut.FindAll("section.inspector-guest").Count.ShouldBe(1), Wait);
        _source.LastFind.ShouldBe(("browser_id", "5f0c7a2e-1d4e-4b7a-9c1d-0e2f3a4b5c9b"));
        _audit.Entries.ShouldHaveSingleItem().GuestId.ShouldBe(GuestId);
    }

    [Fact]
    public void A_merged_guest_is_followed_into_the_guest_it_was_merged_into()
    {
        AsViewer();
        var cut = Render<MemoryInspector>(p => p.Add(c => c.TenantId, TenantId).Add(c => c.GuestId, GuestId));

        var known = Guid.NewGuid();
        _source.AddGuest(known);
        _source.MergedInto[GuestId] = known;

        cut.WaitForAssertion(() => cut.Find("p.notice").TextContent.ShouldContain("was merged into this guest"), Wait);
        _audit.Entries.Select(e => e.GuestId).ShouldBe([GuestId, known]);
    }

    [Fact]
    public void An_unknown_guest_is_not_found_and_nothing_is_logged()
    {
        AsViewer();

        var cut = Render<MemoryInspector>(p => p.Add(c => c.TenantId, TenantId).Add(c => c.GuestId, Guid.NewGuid()));

        cut.Markup.ShouldContain("Guest not found");
        _audit.Entries.ShouldBeEmpty();
    }

    [Fact]
    public void A_failing_poll_keeps_the_view_and_recovers()
    {
        AsViewer();
        _source.Write(GuestId, "add", Fact());
        var cut = Render<MemoryInspector>(p => p.Add(c => c.TenantId, TenantId).Add(c => c.GuestId, GuestId));

        _source.Fail = true;
        cut.WaitForAssertion(() => cut.Find(".inspector-live").TextContent.ShouldContain("Reconnecting"), Wait);
        cut.FindAll("ol.changes > li").Count.ShouldBe(1);

        _source.Fail = false;
        cut.WaitForAssertion(() => cut.Find(".inspector-live").TextContent.ShouldContain("Live"), Wait);
        _audit.Entries.ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData("add", "new", "positive")]
    [InlineData("update", "superseded", "caution")]
    [InlineData("reinforce", "reinforced", "neutral")]
    [InlineData("delete", "deleted", "critical")]
    [InlineData("expire", "expired", "caution")]
    [InlineData("something_new", "something_new", "neutral")]
    public void Each_audit_action_has_a_label_and_tone(string action, string label, string tone) =>
        MemoryInspector.Describe(action).ShouldBe((label, tone));

    private void AsViewer() => AddAuthorization().SetAuthorized("viewer").SetRoles(AdminRoles.Viewer);

    /// <summary>An in-memory, thread-safe <see cref="IMemoryInspectorSource"/>: the poll runs on a timer thread.</summary>
    private sealed class FakeSource : IMemoryInspectorSource
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<Guid, List<InspectorChange>> _changes = [];
        private readonly Dictionary<Guid, Dictionary<Guid, FactRow>> _facts = [];
        private DateTimeOffset _clock = At;
        private int _changeReads;

        public Guid? Latest { get; set; }

        public bool Fail { get; set; }

        public System.Collections.Concurrent.ConcurrentDictionary<Guid, Guid> MergedInto { get; } = new();

        public System.Collections.Concurrent.ConcurrentDictionary<string, Guid> References { get; } = new();

        public (string? Kind, string? Value) LastFind { get; private set; }

        public int ChangeReads => Volatile.Read(ref _changeReads);

        public void AddGuest(Guid guestId)
        {
            lock (_gate)
            {
                _changes[guestId] = [];
                _facts[guestId] = [];
            }
        }

        /// <summary>Records a change as the write cycle would: an audit row, and the fact active or not.</summary>
        public void Write(Guid guestId, string action, FactRow fact)
        {
            lock (_gate)
            {
                _clock = _clock.AddSeconds(1);
                _changes[guestId].Add(new InspectorChange(Guid.NewGuid(), _clock, action, "gpt-5-mini/extraction.v3+travel.v1", fact));
                if (fact.Status == "active")
                {
                    _facts[guestId][fact.Id] = fact;
                }
                else
                {
                    _facts[guestId].Remove(fact.Id);
                }
            }
        }

        public Task<string?> TenantNameAsync(Guid tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(tenantId == TenantId ? "skywings" : null);

        public Task<bool> ExistsAsync(Guid tenantId, Guid guestId, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                return Task.FromResult(tenantId == TenantId && _changes.ContainsKey(guestId));
            }
        }

        public Task<GuestSearchResult> FindAsync(Guid tenantId, string? kind, string? value, CancellationToken cancellationToken = default)
        {
            Throw();
            LastFind = (kind, value);
            return Task.FromResult(value is not null && References.TryGetValue(value, out var guestId)
                ? new GuestSearchResult(GuestSearchStatus.Found, guestId)
                : new GuestSearchResult(GuestSearchStatus.NotFound, Message: "No guest with this reference in the tenant."));
        }

        public Task<Guid?> LatestGuestAsync(Guid tenantId, CancellationToken cancellationToken = default)
        {
            Throw();
            return Task.FromResult(Latest);
        }

        public Task<Guid?> MergedIntoAsync(Guid tenantId, Guid guestId, CancellationToken cancellationToken = default)
        {
            Throw();
            return Task.FromResult(MergedInto.TryGetValue(guestId, out var target) ? target : (Guid?)null);
        }

        public Task<GuestSummary?> GetSummaryAsync(Guid tenantId, Guid guestId, CancellationToken cancellationToken = default)
        {
            Throw();
            lock (_gate)
            {
                return Task.FromResult(_changes.ContainsKey(guestId)
                    ? Summary(new IdentityRow("browser_id", "5f0c7a2e-1d4e-4b7a-9c1d-0e2f3a4b5c9b", At)) with { Id = guestId, ActiveFacts = _facts[guestId].Count }
                    : null);
            }
        }

        public Task<IReadOnlyList<FactRow>> GetActiveFactsAsync(Guid tenantId, Guid guestId, CancellationToken cancellationToken = default)
        {
            Throw();
            lock (_gate)
            {
                return Task.FromResult<IReadOnlyList<FactRow>>([.. _facts[guestId].Values]);
            }
        }

        public Task<IReadOnlyList<InspectorChange>> GetChangesAsync(
            Guid tenantId, Guid guestId, DateTimeOffset? since, int max, CancellationToken cancellationToken = default)
        {
            Throw();
            Interlocked.Increment(ref _changeReads);
            lock (_gate)
            {
                return Task.FromResult<IReadOnlyList<InspectorChange>>(
                    [.. _changes[guestId].Where(c => since is null || c.At >= since).OrderByDescending(c => c.At).Take(max)]);
            }
        }

        private void Throw()
        {
            if (Fail)
            {
                throw new InvalidOperationException("The database is unavailable.");
            }
        }
    }

    private sealed class RecordingAudit : IAdminAudit
    {
        private readonly List<(AdminAccessAction Action, Guid GuestId, IReadOnlyDictionary<string, object?> Details)> _entries = [];

        public IReadOnlyList<(AdminAccessAction Action, Guid GuestId, IReadOnlyDictionary<string, object?> Details)> Entries
        {
            get
            {
                lock (_entries)
                {
                    return [.. _entries];
                }
            }
        }

        public Task RecordAsync(
            ClaimsPrincipal staff, AdminAccessAction action, Guid tenantId, Guid guestId, IReadOnlyDictionary<string, object?> details, CancellationToken cancellationToken = default)
        {
            lock (_entries)
            {
                _entries.Add((action, guestId, details));
            }

            return Task.CompletedTask;
        }
    }
}
