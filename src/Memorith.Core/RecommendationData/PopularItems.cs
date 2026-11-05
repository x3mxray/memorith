using Memorith.Core.Behaviour;
using Memorith.Core.Tenancy;

namespace Memorith.Core.RecommendationData;

/// <summary>
/// One row of <c>popular_items</c>: a tenant's ranked popular products for one <see cref="Scope"/> (global, or
/// one category). The fallback for guests without a profile and for degraded mode (architecture §5.3).
/// Batch-computed by the recommendation-data job, which replaces a tenant's rows in one transaction.
/// </summary>
public sealed class PopularItems : ITenantOwned
{
    public PopularItems(Guid tenantId, string scope, string items, DateTimeOffset computedAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(items);
        TenantId = tenantId;
        Scope = scope;
        Items = items;
        ComputedAt = computedAt;
    }

    public Guid TenantId { get; private set; }

    /// <summary><see cref="PopularScope.Global"/> or <see cref="PopularScope.ForCategory"/>.</summary>
    public string Scope { get; private set; }

    /// <summary>
    /// The ranked list as JSON (<c>jsonb</c>): <c>[{"sku":"A-1","score":12.5}, …]</c>, best first. Only active
    /// products known to the catalog are listed.
    /// </summary>
    public string Items { get; private set; }

    public DateTimeOffset ComputedAt { get; private set; }
}

/// <summary>Names of <c>popular_items.scope</c> values.</summary>
public static class PopularScope
{
    /// <summary>The whole catalog of a tenant.</summary>
    public const string Global = "global";

    /// <summary>Prefix of a category scope, e.g. <c>category:running shoes</c>.</summary>
    public const string CategoryPrefix = "category:";

    /// <summary>Longest scope stored.</summary>
    public const int MaxLength = 256;

    /// <summary>
    /// The scope of one category. The key is normalized like a category <c>behaviour_aggregate</c> key (trimmed,
    /// lower-cased, cut to <see cref="BehaviourAggregate.MaxKeyLength"/>), so a guest's top category affinities
    /// map straight to scopes.
    /// </summary>
    public static string ForCategory(string category) =>
        CategoryPrefix + BehaviourAggregate.NormalizeKey(AffinityDimension.Category, category);
}
