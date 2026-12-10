using System.Security.Claims;
using System.Text.Json;
using Memorith.Core.Access;
using Memorith.Core.Tenancy;
using Memorith.Infrastructure.Persistence;

namespace Memorith.Admin.Guests;

/// <summary>
/// Writes <c>admin_access_log</c> (architecture §10): every view, export, edit, erasure and playground run on a guest's
/// data. Append-only. Callers record <em>before</em> they show or change anything, so a failed write stops the access.
/// </summary>
public interface IAdminAudit
{
    /// <summary>
    /// Records that <paramref name="staff"/> did <paramref name="action"/> on the guest. <paramref name="details"/> is
    /// serialized to a JSON object and must name what was opened or done, never the guest's data.
    /// </summary>
    /// <exception cref="InvalidOperationException"><paramref name="staff"/> is not a signed-in staff account.</exception>
    Task RecordAsync(
        ClaimsPrincipal staff,
        AdminAccessAction action,
        Guid tenantId,
        Guid guestId,
        IReadOnlyDictionary<string, object?> details,
        CancellationToken cancellationToken = default);
}

/// <summary><see cref="IAdminAudit"/> on <see cref="MemorithDbContext"/>: one row, its own short transaction, in a scope for the tenant.</summary>
internal sealed class AdminAudit(IServiceScopeFactory scopes, TimeProvider clock) : IAdminAudit
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task RecordAsync(
        ClaimsPrincipal staff,
        AdminAccessAction action,
        Guid tenantId,
        Guid guestId,
        IReadOnlyDictionary<string, object?> details,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(staff);
        ArgumentNullException.ThrowIfNull(details);
        var (userId, userName) = StaffIdentity.Of(staff);

        var now = clock.GetUtcNow();
        var entry = new AdminAccessLogEntry(
            Guid.CreateVersion7(now), tenantId, userId, userName, action, guestId, JsonSerializer.Serialize(details, Json), now);

        await using var scope = TenantScope.Create(scopes, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        db.AdminAccessLog.Add(entry);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>The staff account behind a principal: the admin identity user id and user name.</summary>
public static class StaffIdentity
{
    /// <exception cref="InvalidOperationException">The principal is not signed in or has no user id.</exception>
    public static (string UserId, string UserName) Of(ClaimsPrincipal staff)
    {
        ArgumentNullException.ThrowIfNull(staff);
        var userId = staff.FindFirstValue(ClaimTypes.NameIdentifier);
        if (staff.Identity?.IsAuthenticated != true || string.IsNullOrWhiteSpace(userId))
        {
            throw new InvalidOperationException("Guest data is only for signed-in staff accounts.");
        }

        var userName = staff.Identity.Name is { Length: > 0 } name ? name : userId;
        return (userId, userName);
    }
}

/// <summary>
/// A DI scope that runs for one tenant: the tenant query filter and the write guard of <see cref="MemorithDbContext"/>
/// follow it. Admin pages switch tenants, and a scope's tenant can be set only once, so every operation gets its own.
/// </summary>
public static class TenantScope
{
    public static AsyncServiceScope Create(IServiceScopeFactory scopes, Guid tenantId)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().SetTenant(tenantId);
        return scope;
    }
}
