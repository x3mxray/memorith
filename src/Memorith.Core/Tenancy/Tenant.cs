namespace Memorith.Core.Tenancy;

/// <summary>One site or brand. Every other table carries its <c>tenant_id</c>.</summary>
public sealed class Tenant
{
    public Tenant(Guid id, string name, DateTimeOffset createdAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Id = id;
        Name = name;
        CreatedAt = createdAt;
    }

    public Guid Id { get; private set; }

    public string Name { get; set; }

    /// <summary>Tenant settings as a JSON object (stored as <c>jsonb</c>).</summary>
    public string Settings { get; set; } = "{}";

    public DateTimeOffset CreatedAt { get; private set; }
}
