namespace Memorith.Core.Recommendations;

/// <summary>
/// What the engine needs to know about a guest: the read model of one <c>guest_profile</c> row (architecture §5.1).
/// T3.1 (the profile builder) produces it from the guest's active facts and behaviour aggregates; the engine never
/// reads facts or aggregates itself. A guest with no profile is passed as <see langword="null"/> in
/// <see cref="RecommendationRequest.Profile"/> and gets popular and category candidates only.
/// </summary>
public sealed record GuestProfile
{
    public required Guid GuestId { get; init; }

    /// <summary>The profile embedding (512 dimensions, the <c>Embedding</c> role); empty when none has been computed yet.</summary>
    public ReadOnlyMemory<float> Embedding { get; init; }

    /// <summary>Hard constraints: exclusions, budget, sizes and already-bought SKUs.</summary>
    public ProfileFilters Filters { get; init; } = ProfileFilters.None;

    /// <summary>
    /// The strongest positive affinities, from facts and from behaviour aggregates, each with a score normalized to
    /// 0..1 by the profile builder (1 = strongest). Typically at most 20.
    /// </summary>
    public IReadOnlyList<Affinity> TopAffinities { get; init; } = [];

    /// <summary>The <c>profile_hash</c>: identifies this profile version (cache keys, rerank cache).</summary>
    public string? ProfileHash { get; init; }

    public DateTimeOffset? UpdatedAt { get; init; }

    public bool HasEmbedding => !Embedding.IsEmpty;
}

/// <summary>The structured <c>guest_profile.filters</c>.</summary>
public sealed record ProfileFilters
{
    public static readonly ProfileFilters None = new();

    /// <summary>Products matching any of these are never recommended ("avoids leather", "no Brand X").</summary>
    public IReadOnlyList<Exclusion> Exclusions { get; init; } = [];

    /// <summary>The price range the guest shops in; null means no budget constraint.</summary>
    public Budget? Budget { get; init; }

    /// <summary>The guest's sizes, optionally per category (shoe size 42, shirt size M).</summary>
    public IReadOnlyList<SizePreference> Sizes { get; init; } = [];

    /// <summary>SKUs the guest already ordered. Filtered out unless the product is in a consumable category.</summary>
    public IReadOnlyList<string> AlreadyBought { get; init; } = [];

    /// <summary>The pack's fact rules that fired for this guest (require, exclude, boost, exclude a named item; T3c.5).</summary>
    public IReadOnlyList<ProfileRule> Rules { get; init; } = [];
}

/// <summary>
/// One product field value the guest must not be shown. <see cref="Field"/> is <c>brand</c>, <c>category</c>,
/// <c>sku</c> or the source name of an attribute; attributes match only when they are configured as filterable
/// (ADR-0014). Values match whole, trimmed and case-insensitively.
/// </summary>
/// <param name="Field">See <see cref="ProductFields"/>.</param>
/// <param name="Value">The value to exclude, for example <c>leather</c>.</param>
/// <param name="FactId">The fact the exclusion came from, if any (shown in the playground).</param>
public sealed record Exclusion(string Field, string Value, Guid? FactId = null);

/// <summary>A price range in the catalog currency. Either bound may be open.</summary>
/// <param name="Currency">When both this and the product's currency are known and differ, the budget is not applied.</param>
public sealed record Budget(decimal? Min, decimal? Max, string? Currency = null);

/// <summary>A size the guest wears; <paramref name="Category"/> null means it applies to every category.</summary>
public sealed record SizePreference(string Value, string? Category = null);

/// <summary>Where an affinity comes from; changes the explanation template.</summary>
public enum AffinityOrigin
{
    /// <summary>Thresholds over behaviour aggregates (views, carts, orders).</summary>
    Behaviour,

    /// <summary>A fact extracted from text or written explicitly ("prefers Nike running shoes").</summary>
    Fact,
}

/// <summary>
/// A positive preference for one product field value. <see cref="Field"/> is <c>brand</c>, <c>category</c>,
/// <c>sku</c>, <c>priceBand</c> (key such as <c>25-50</c> or <c>250+</c>, see <c>PriceBands</c>) or a filterable
/// attribute's source name.
/// </summary>
/// <param name="Score">0..1; values outside are clamped.</param>
/// <param name="Label">How the explanation names it, e.g. "Nike running shoes"; defaults to the matched value.</param>
public sealed record Affinity(
    string Field,
    string Value,
    double Score,
    AffinityOrigin Origin = AffinityOrigin.Behaviour,
    string? Label = null,
    Guid? FactId = null);

/// <summary>The well-known field names used by exclusions, affinities and boost rules; anything else is an attribute.</summary>
public static class ProductFields
{
    public const string Brand = "brand";
    public const string Category = "category";
    public const string Sku = "sku";
    public const string PriceBand = "priceBand";
}
