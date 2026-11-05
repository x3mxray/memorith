namespace Memorith.Core.Tenancy;

/// <summary>
/// Marks an entity that belongs to exactly one tenant. Persistence enforces <c>tenant_id</c>
/// on every query and every insert for these types.
/// </summary>
public interface ITenantOwned
{
    Guid TenantId { get; }
}
