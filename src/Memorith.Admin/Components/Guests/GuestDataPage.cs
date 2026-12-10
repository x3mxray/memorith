using System.Security.Claims;
using Memorith.Admin.Guests;
using Memorith.Admin.Identity;
using Memorith.Core.Access;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace Memorith.Admin.Components.Guests;

/// <summary>
/// Base class of every Admin page that shows a guest's data (architecture §10): it knows the signed-in staff member,
/// what they may do, and the <see cref="PiiMasker"/> for their role, and it writes an <c>admin_access_log</c> row for
/// every load of a guest's data before the data is read (<see cref="LoadGuestDataAsync{T}"/>). Pages read guest data only
/// through that method, so no load goes unlogged.
/// </summary>
public abstract class GuestDataPage : ComponentBase
{
    private bool _staffKnown;

    [CascadingParameter]
    private Task<AuthenticationState>? AuthenticationState { get; set; }

    [Inject]
    private IAdminAudit Audit { get; set; } = default!;

    [Inject]
    private IAuthorizationService Authorization { get; set; } = default!;

    /// <summary>The signed-in staff member.</summary>
    protected ClaimsPrincipal Staff { get; private set; } = new();

    /// <summary>Unmasked view, add and delete facts (Editor).</summary>
    protected bool CanEdit { get; private set; }

    /// <summary>Erasure and export (PrivacyOfficer).</summary>
    protected bool CanErase { get; private set; }

    /// <summary>Masks identifiers and free text unless the staff member <see cref="CanEdit"/>.</summary>
    protected PiiMasker Mask { get; private set; } = PiiMasker.Masking;

    protected override async Task OnInitializedAsync() => await EnsureStaffAsync().ConfigureAwait(true);

    /// <summary>
    /// Records a <see cref="AdminAccessAction.View"/> of the guest's data, then runs <paramref name="load"/>. If the log
    /// write fails, the data is not loaded.
    /// </summary>
    /// <param name="tenantId">The guest's tenant.</param>
    /// <param name="guestId">The guest whose data is loaded.</param>
    /// <param name="view">What is being opened (a tab name), recorded in the row's details.</param>
    /// <param name="load">Reads the data; runs only after the row is written.</param>
    /// <param name="cancellationToken">Cancels the log write and the load.</param>
    protected async Task<T> LoadGuestDataAsync<T>(
        Guid tenantId, Guid guestId, string view, Func<CancellationToken, Task<T>> load, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(view);
        ArgumentNullException.ThrowIfNull(load);
        await EnsureStaffAsync().ConfigureAwait(true);
        await Audit.RecordAsync(Staff, AdminAccessAction.View, tenantId, guestId, new Dictionary<string, object?>
        {
            ["view"] = view,
            ["masked"] = Mask.IsMasking,
        }, cancellationToken).ConfigureAwait(true);
        return await load(cancellationToken).ConfigureAwait(true);
    }

    private async Task EnsureStaffAsync()
    {
        if (_staffKnown)
        {
            return;
        }

        if (AuthenticationState is null)
        {
            throw new InvalidOperationException("Guest pages need the authentication state (AuthorizeRouteView or CascadingAuthenticationState).");
        }

        Staff = (await AuthenticationState.ConfigureAwait(true)).User;
        CanEdit = (await Authorization.AuthorizeAsync(Staff, AdminPolicies.CanEdit).ConfigureAwait(true)).Succeeded;
        CanErase = (await Authorization.AuthorizeAsync(Staff, AdminPolicies.CanErase).ConfigureAwait(true)).Succeeded;
        Mask = PiiMasker.For(CanEdit);
        _staffKnown = true;
    }
}
