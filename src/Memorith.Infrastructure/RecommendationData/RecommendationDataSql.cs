using Memorith.Core.Behaviour;
using Memorith.Core.RecommendationData;

namespace Memorith.Infrastructure.RecommendationData;

/// <summary>
/// The set-based SQL of the recommendation-data jobs. Every statement is bound to one tenant (<c>@tenant</c>):
/// raw SQL bypasses the EF tenant query filter, so the filter is written out on every table.
/// </summary>
internal static class RecommendationDataSql
{
    /// <summary>Most lines read from one signal, the same cap as the Ingestion Worker (<c>SignalPayload</c>).</summary>
    public const int MaxLinesPerSignal = 100;

    /// <summary>
    /// Product lines of the tenant's signals of <c>@kinds</c> in <c>[@since, @now]</c>, one row per (signal, SKU),
    /// read the way <c>SignalPayload.Parse</c> reads them: <c>data.items</c>, <c>data.lines</c> or
    /// <c>data.products</c> when one is an array, otherwise <c>data</c> itself; the SKU is the line's
    /// <c>productId</c>, else its <c>sku</c> (non-blank strings, trimmed). Synthetic (persona) guests are left out.
    /// </summary>
    private static readonly string Lines = $"""
        lines AS (
            SELECT DISTINCT s.id AS signal_id, s.kind, s.occurred_at, l.sku
            FROM signal s
            JOIN guest g ON g.id = s.guest_id AND g.tenant_id = @tenant AND NOT g.is_synthetic
            CROSS JOIN LATERAL jsonb_array_elements(CASE
                    WHEN jsonb_typeof(s.payload -> 'data' -> 'items') = 'array' THEN s.payload -> 'data' -> 'items'
                    WHEN jsonb_typeof(s.payload -> 'data' -> 'lines') = 'array' THEN s.payload -> 'data' -> 'lines'
                    WHEN jsonb_typeof(s.payload -> 'data' -> 'products') = 'array' THEN s.payload -> 'data' -> 'products'
                    WHEN jsonb_typeof(s.payload -> 'data') = 'object' THEN jsonb_build_array(s.payload -> 'data')
                    ELSE '[]'::jsonb
                END) WITH ORDINALITY AS line(value, n)
            CROSS JOIN LATERAL (SELECT COALESCE(
                    CASE WHEN jsonb_typeof(line.value -> 'productId') = 'string' THEN NULLIF(btrim(line.value ->> 'productId'), '') END,
                    CASE WHEN jsonb_typeof(line.value -> 'sku') = 'string' THEN NULLIF(btrim(line.value ->> 'sku'), '') END) AS sku) l
            WHERE s.tenant_id = @tenant
              AND s.kind = ANY(@kinds)
              AND s.occurred_at >= @since AND s.occurred_at <= @now
              AND line.n <= {MaxLinesPerSignal}
              AND l.sku IS NOT NULL AND length(l.sku) <= {CoPurchase.MaxSkuLength}
        )
        """;

    /// <summary>Removes the tenant's co-purchase rows (the job replaces them all in one transaction).</summary>
    public const string DeleteCoPurchase = "DELETE FROM co_purchase WHERE tenant_id = @tenant";

    /// <summary>
    /// Inserts the tenant's co-purchase pairs, both directions. A basket is one ORDER signal's distinct SKUs;
    /// baskets with more than <c>@max_basket</c> products are skipped. <c>weight = support / √(n_a · n_b)</c>
    /// (cosine), where <c>n_x</c> counts the eligible baskets containing x; pairs below <c>@min_support</c> are
    /// dropped and each product keeps its <c>@max_neighbours</c> strongest neighbours.
    /// </summary>
    public static readonly string InsertCoPurchase = $"""
        WITH {Lines},
        eligible AS (
            SELECT signal_id, sku FROM lines
            WHERE signal_id IN (SELECT signal_id FROM lines GROUP BY signal_id HAVING count(*) <= @max_basket)
        ),
        item_orders AS (SELECT sku, count(*)::float8 AS n FROM eligible GROUP BY sku),
        pairs AS (
            SELECT a.sku AS product_a, b.sku AS product_b, count(*) AS support
            FROM eligible a JOIN eligible b ON a.signal_id = b.signal_id AND a.sku <> b.sku
            GROUP BY a.sku, b.sku
            HAVING count(*) >= @min_support
        ),
        ranked AS (
            SELECT p.product_a, p.product_b, p.support, p.support / sqrt(na.n * nb.n) AS weight,
                   row_number() OVER (PARTITION BY p.product_a ORDER BY p.support / sqrt(na.n * nb.n) DESC, p.support DESC, p.product_b) AS rn
            FROM pairs p
            JOIN item_orders na ON na.sku = p.product_a
            JOIN item_orders nb ON nb.sku = p.product_b
        )
        INSERT INTO co_purchase (tenant_id, product_a, product_b, weight, support, computed_at)
        SELECT @tenant, product_a, product_b, weight, support, @now
        FROM ranked
        WHERE rn <= @max_neighbours
        """;

    /// <summary>Removes the tenant's popular-items lists (the job replaces them all in one transaction).</summary>
    public const string DeletePopularItems = "DELETE FROM popular_items WHERE tenant_id = @tenant";

    /// <summary>
    /// Inserts the tenant's popular-items lists: the global list and one per catalog category. A product's score
    /// is the sum over its ORDER lines, ADDs and VIEWs of <c>weight(kind) · 2^(−age / half-life)</c> (each signal
    /// counts a product once). Only products in the catalog that are not inactive or removed are listed; stock is
    /// left to the live filter on the read path. Categories come from <c>product.categories</c>, normalized like
    /// category affinity keys.
    /// </summary>
    public static readonly string InsertPopularItems = $"""
        WITH {Lines},
        scored AS (
            SELECT sku, sum(
                       CASE kind WHEN 'order' THEN @order_weight WHEN 'add' THEN @add_weight ELSE @view_weight END
                       * power(2.0::float8, -(extract(epoch FROM (@now - occurred_at))::float8) / @half_life_seconds)) AS score
            FROM lines
            GROUP BY sku
        ),
        active AS (
            SELECT s.sku, s.score, p.categories
            FROM scored s
            JOIN product p ON p.tenant_id = @tenant AND p.sku = s.sku
            WHERE p.is_active IS DISTINCT FROM false AND p.removed_at IS NULL AND s.score > 0
        ),
        scoped AS (
            SELECT '{PopularScope.Global}' AS scope, sku, score FROM active
            UNION
            SELECT '{PopularScope.CategoryPrefix}' || left(lower(btrim(c)), {BehaviourAggregate.MaxKeyLength}), a.sku, a.score
            FROM active a CROSS JOIN LATERAL unnest(a.categories) AS c
            WHERE btrim(c) <> ''
        ),
        ranked AS (
            SELECT scope, sku, score, row_number() OVER (PARTITION BY scope ORDER BY score DESC, sku) AS rn
            FROM scoped
        )
        INSERT INTO popular_items (tenant_id, scope, items, computed_at)
        SELECT @tenant, scope, jsonb_agg(jsonb_build_object('sku', sku, 'score', round(score::numeric, 6)) ORDER BY rn), @now
        FROM ranked
        WHERE rn <= @max_items
        GROUP BY scope
        """;
}
