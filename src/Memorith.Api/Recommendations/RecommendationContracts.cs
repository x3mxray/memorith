using Memorith.Infrastructure.Recommendations;

namespace Memorith.Api.Recommendations;

// The response of GET /v1/recommendations/{guestRef}. Shared with the Sitecore Personalize Connection sample (T4.4),
// so it is a stable contract: add optional members, never rename or remove one.

/// <summary>A ranked list of products for one placement.</summary>
/// <param name="Slot">The placement asked for (lower case), e.g. <c>home</c>, <c>pdp</c>, <c>cart</c>.</param>
/// <param name="Source">
/// Where the list came from: <c>cache</c> (the guest's session list), <c>computed</c> (computed now on a cache miss and
/// cached) or <c>popular</c> (the tenant's popular items: unknown guest, a guest without a profile yet, or degraded mode).
/// </param>
/// <param name="Degraded">True when part of the system was unavailable and a fallback was served.</param>
/// <param name="Items">Best first; at most <c>limit</c>. Every item was re-checked against the current catalog (active, in stock, price).</param>
public sealed record RecommendationsResponse(
    string Slot,
    string Source,
    bool Degraded,
    IReadOnlyList<RecommendationItemResponse> Items)
{
    internal static RecommendationsResponse From(RecommendationReadResult result) => new(
        result.Slot,
        SourceName(result.Source),
        result.Degraded,
        [.. (result.Items ?? []).Select(RecommendationItemResponse.From)]);

    internal static string SourceName(RecommendationSource source) => source switch
    {
        RecommendationSource.Cache => "cache",
        RecommendationSource.Computed => "computed",
        _ => "popular",
    };
}

/// <summary>One recommended product, with its current price and why it is recommended.</summary>
/// <param name="Rank">1-based position.</param>
/// <param name="Sku">The product SKU (as in the catalog and in events).</param>
/// <param name="Name">The product name.</param>
/// <param name="Url">The product page URL.</param>
/// <param name="Image">The product image URL.</param>
/// <param name="Price">The current list price.</param>
/// <param name="SalePrice">The current sale price, when the product is on sale.</param>
/// <param name="Currency">ISO 4217 currency of the prices.</param>
/// <param name="Score">Relevance score (higher is better); comparable only within one response.</param>
/// <param name="Explanation">Why the product is recommended.</param>
/// <param name="ItemId">The catalog item id, the same value as <paramref name="Sku"/> (the business-neutral name, ADR-0015).</param>
/// <param name="Kind">The item kind (<c>destination</c>, <c>hotel</c>); null when the catalog has no kinds.</param>
public sealed record RecommendationItemResponse(
    int Rank,
    string Sku,
    string? Name,
    string? Url,
    string? Image,
    decimal? Price,
    decimal? SalePrice,
    string? Currency,
    double Score,
    RecommendationExplanationResponse Explanation,
    string? ItemId = null,
    string? Kind = null)
{
    internal static RecommendationItemResponse From(ServedRecommendation item) => new(
        item.Rank,
        item.Product.Sku,
        item.Product.Name,
        item.Product.Url,
        item.Product.ImageUrl,
        item.Product.Price,
        item.Product.SalePrice,
        item.Product.Currency,
        item.Score,
        new RecommendationExplanationResponse(item.Explanation.Key, item.Explanation.Args, item.Explanation.Text),
        item.Product.Sku,
        item.Product.Kind);
}

/// <summary>A template explanation: localize by <see cref="Key"/> and <see cref="Args"/>, or show <see cref="Text"/>.</summary>
/// <param name="Key">Template key, e.g. <c>reason.brand</c>, <c>reason.preference</c>, <c>reason.bought_together</c>, <c>reason.popular</c>.</param>
/// <param name="Args">Template arguments, e.g. <c>{"brand":"Nike"}</c>.</param>
/// <param name="Text">The rendered text (English, or the tenant's template override), e.g. "Because you like Nike".</param>
public sealed record RecommendationExplanationResponse(string Key, IReadOnlyDictionary<string, string> Args, string Text);
