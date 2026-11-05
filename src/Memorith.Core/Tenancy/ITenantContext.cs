namespace Memorith.Core.Tenancy;

/// <summary>
/// The tenant the current unit of work (HTTP request, message handler, job) runs for.
/// Registered as a scoped service; the API sets it from the caller's credentials and
/// handlers set it from the message.
/// </summary>
public interface ITenantContext
{
    /// <summary>The current tenant, or <see langword="null"/> when no tenant has been set.</summary>
    Guid? TenantId { get; }
}

/// <summary>
/// Default scoped <see cref="ITenantContext"/>. The tenant can be set once per scope; setting a
/// different tenant afterwards throws, so a scope can never silently switch tenants.
/// </summary>
public sealed class TenantContext : ITenantContext
{
    public Guid? TenantId { get; private set; }

    public void SetTenant(Guid tenantId)
    {
        if (tenantId == Guid.Empty)
        {
            throw new ArgumentException("Tenant id must not be empty.", nameof(tenantId));
        }

        if (TenantId is { } current && current != tenantId)
        {
            throw new InvalidOperationException(
                $"This scope already runs for tenant {current}; it cannot switch to {tenantId}.");
        }

        TenantId = tenantId;
    }
}
