using Memorith.Core.Insights;

namespace Memorith.Infrastructure.Insights;

/// <summary>The <c>Insights</c> section (architecture §9, §13; T4d.9): memory aggregates for marketer agents.</summary>
public sealed class InsightsOptions
{
    public const string SectionName = "Insights";

    /// <summary>
    /// Groups smaller than this are never returned, as a current or a past count. Default 20; at least
    /// <see cref="SegmentPrivacy.MinGroupSizeFloor"/>. A demo tenant may lower it per tenant.
    /// </summary>
    public int MinGroupSize { get; set; } = 20;

    /// <summary>How far back <c>since</c> may reach. Default 90 days.</summary>
    public TimeSpan MaxLookback { get; set; } = TimeSpan.FromDays(90);

    /// <summary>Per tenant (key: the tenant id as a GUID).</summary>
    public Dictionary<string, InsightsTenantOptions> Tenants { get; } = new(StringComparer.OrdinalIgnoreCase);

    public InsightsRecordOptions Record { get; } = new();

    /// <summary>The minimum group size for <paramref name="tenantId"/>.</summary>
    public int MinGroupSizeFor(Guid tenantId) =>
        Tenants.TryGetValue(tenantId.ToString(), out var tenant) && tenant.MinGroupSize is { } size ? size : MinGroupSize;

    /// <summary>Every problem with the section, for <c>ValidateOnStart</c>.</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (MinGroupSize < SegmentPrivacy.MinGroupSizeFloor)
        {
            errors.Add($"Insights:MinGroupSize must be at least {SegmentPrivacy.MinGroupSizeFloor}.");
        }

        foreach (var (key, tenant) in Tenants)
        {
            if (!Guid.TryParse(key, out _))
            {
                errors.Add($"Insights:Tenants:{key}: the key must be a tenant id (GUID).");
            }

            if (tenant.MinGroupSize < SegmentPrivacy.MinGroupSizeFloor)
            {
                errors.Add($"Insights:Tenants:{key}:MinGroupSize must be at least {SegmentPrivacy.MinGroupSizeFloor}.");
            }
        }

        if (MaxLookback <= TimeSpan.Zero || MaxLookback > TimeSpan.FromDays(400))
        {
            errors.Add("Insights:MaxLookback must be positive and at most 400 days.");
        }

        return errors;
    }
}

/// <summary><c>Insights:Tenants:{tenantId}</c>.</summary>
public sealed class InsightsTenantOptions
{
    public int? MinGroupSize { get; set; }
}

/// <summary><c>Insights:Record</c>: the Workers' recorder of segment memberships.</summary>
public sealed class InsightsRecordOptions
{
    /// <summary>Whether this Workers process records <c>trait_membership</c> on <c>MemoryChanged</c>. On by default.</summary>
    public bool Enabled { get; set; } = true;
}
