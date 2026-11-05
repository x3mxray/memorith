using Memorith.Core.Catalog;
using Memorith.Core.Tenancy;

namespace Memorith.Core.RecommendationData;

/// <summary>
/// One row of <c>co_purchase</c>: how strongly <see cref="ProductB"/> is bought together with
/// <see cref="ProductA"/>. Products are keyed by SKU (<c>product.sku</c>, which is also what order lines carry).
/// Batch-computed from ORDER signals by the recommendation-data job, which replaces a tenant's rows in one
/// transaction; never written anywhere else.
/// </summary>
/// <remarks>
/// <para><b>Both directions are stored</b>: a pair appears as (a, b) and as (b, a) with the same weight, so
/// "neighbours of a" is one index range scan on the primary key <c>(tenant_id, product_a, …)</c>. Each product keeps
/// only its top <i>N</i> neighbours, so after that cut a pair can be present in one direction only.</para>
/// <para><see cref="Weight"/> is the cosine similarity of the two products' order sets,
/// <c>support / √(orders(a) · orders(b))</c>, in (0, 1]; <see cref="Support"/> is the number of orders that
/// contained both.</para>
/// </remarks>
public sealed class CoPurchase : ITenantOwned
{
    /// <summary>Longest SKU stored, the same as <c>product.sku</c>.</summary>
    public const int MaxSkuLength = CatalogFieldMapper.MaxSkuLength;

    public CoPurchase(Guid tenantId, string productA, string productB, double weight, int support, DateTimeOffset computedAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(productA);
        ArgumentException.ThrowIfNullOrWhiteSpace(productB);
        TenantId = tenantId;
        ProductA = productA;
        ProductB = productB;
        Weight = weight;
        Support = support;
        ComputedAt = computedAt;
    }

    public Guid TenantId { get; private set; }

    /// <summary>The product whose neighbours these are (SKU).</summary>
    public string ProductA { get; private set; }

    /// <summary>The neighbour (SKU).</summary>
    public string ProductB { get; private set; }

    /// <summary>Cosine similarity of the two products' order sets, in (0, 1].</summary>
    public double Weight { get; private set; }

    /// <summary>Orders in the lookback window that contained both products.</summary>
    public int Support { get; private set; }

    public DateTimeOffset ComputedAt { get; private set; }
}
