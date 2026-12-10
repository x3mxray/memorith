using System.Security.Claims;
using Bunit;
using Memorith.Admin.Components.Guests;
using Memorith.Admin.Guests;
using Memorith.Admin.Identity;
using Memorith.Core.Access;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Memorith.Admin.Tests;

/// <summary>The base component of guest pages (T3b.2): every load of guest data is logged first, with the role's masking.</summary>
public sealed class GuestDataPageTests : BunitContext
{
    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly Guid GuestId = Guid.NewGuid();

    private readonly RecordingAudit _audit = new();

    public GuestDataPageTests() => Services.AddSingleton<IAdminAudit>(_audit);

    [Fact]
    public void A_load_is_logged_as_a_view_before_the_data_is_read()
    {
        AddAuthorization().SetAuthorized("viewer").SetRoles(AdminRoles.Viewer);

        var cut = Render<ProbePage>(p => p.Add(c => c.Events, _audit.Events));

        _audit.Events.ShouldBe(["log", "load"]);
        var entry = _audit.Entries.ShouldHaveSingleItem();
        entry.Action.ShouldBe(AdminAccessAction.View);
        entry.TenantId.ShouldBe(TenantId);
        entry.GuestId.ShouldBe(GuestId);
        entry.Details["view"].ShouldBe("probe");
        entry.Details["masked"].ShouldBe(true);
        cut.Markup.ShouldContain("masking:True");
    }

    [Fact]
    public void An_editor_loads_unmasked_and_the_row_says_so()
    {
        AddAuthorization().SetAuthorized("editor").SetRoles(AdminRoles.Editor).SetPolicies(AdminPolicies.CanEdit);

        var cut = Render<ProbePage>(p => p.Add(c => c.Events, _audit.Events));

        _audit.Entries.ShouldHaveSingleItem().Details["masked"].ShouldBe(false);
        cut.Markup.ShouldContain("masking:False");
    }

    [Fact]
    public void A_failed_log_write_stops_the_load()
    {
        AddAuthorization().SetAuthorized("viewer").SetRoles(AdminRoles.Viewer);
        _audit.Fail = true;

        Should.Throw<Exception>(() => Render<ProbePage>(p => p.Add(c => c.Events, _audit.Events)));

        _audit.Events.ShouldNotContain("load");
    }

    /// <summary>A guest page that loads once and renders its masking.</summary>
    private sealed class ProbePage : GuestDataPage
    {
        [Microsoft.AspNetCore.Components.Parameter]
        public List<string> Events { get; set; } = [];

        protected override async Task OnInitializedAsync()
        {
            await base.OnInitializedAsync();
            await LoadGuestDataAsync(TenantId, GuestId, "probe", _ =>
            {
                Events.Add("load");
                return Task.FromResult(0);
            });
        }

        protected override void BuildRenderTree(RenderTreeBuilder builder) =>
            builder.AddContent(0, $"masking:{Mask.IsMasking}");
    }

    private sealed class RecordingAudit : IAdminAudit
    {
        public List<string> Events { get; } = [];

        public List<(AdminAccessAction Action, Guid TenantId, Guid GuestId, IReadOnlyDictionary<string, object?> Details)> Entries { get; } = [];

        public bool Fail { get; set; }

        public Task RecordAsync(
            ClaimsPrincipal staff, AdminAccessAction action, Guid tenantId, Guid guestId, IReadOnlyDictionary<string, object?> details, CancellationToken cancellationToken = default)
        {
            if (Fail)
            {
                throw new InvalidOperationException("The access log is unavailable.");
            }

            Events.Add("log");
            Entries.Add((action, tenantId, guestId, details));
            return Task.CompletedTask;
        }
    }
}
