using System.Security.Claims;
using Memorith.Core.Access;
using Memorith.Core.Memory;
using Memorith.Infrastructure.Erasure;

namespace Memorith.Admin.Guests;

/// <summary>
/// The explorer's erasure button (PrivacyOfficer only, architecture §10.1, §13; T5.1). The access is written to
/// <c>admin_access_log</c> first (action <c>erase</c>; if that fails, nothing happens), then <see cref="GuestErasureRequests"/>
/// marks the guest erasing and publishes <c>GuestErased</c> in one transaction (requested by <c>admin/{user}</c>). The
/// Workers erase; the page shows the guest's status.
/// </summary>
public sealed class GuestErasureAction(IServiceScopeFactory scopes, IAdminAudit audit)
{
    public async Task<AdminActionResult> EraseAsync(ClaimsPrincipal staff, Guid tenantId, Guid guestId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(staff);
        var (_, userName) = StaffIdentity.Of(staff);

        // Logged before the change; no identifiers or values, only what was done.
        await audit.RecordAsync(staff, AdminAccessAction.Erase, tenantId, guestId, new Dictionary<string, object?>
        {
            ["operation"] = "erase_guest",
        }, cancellationToken).ConfigureAwait(false);

        await using var scope = TenantScope.Create(scopes, tenantId);
        var erasures = scope.ServiceProvider.GetRequiredService<GuestErasureRequests>();
        var result = await erasures.RequestAsync(tenantId, guestId, FactActors.Admin(userName), cancellationToken).ConfigureAwait(false);
        return result.Outcome switch
        {
            ErasureRequestOutcome.Requested => AdminActionResult.Done("erasure_requested"),
            ErasureRequestOutcome.AlreadyPending => AdminActionResult.Done("erasure_pending"),
            ErasureRequestOutcome.AlreadyErased => AdminActionResult.Done("already_erased"),
            _ => AdminActionResult.Failed("No such guest in this tenant."),
        };
    }
}
