using System.Globalization;
using Memorith.Core.Verticals;

namespace Memorith.Core.Recommendations;

/// <summary>Why a candidate was dropped by a hard filter.</summary>
public enum FilterReasonCode
{
    /// <summary>The product belongs to another tenant (a provider bug; never shown).</summary>
    OtherTenant,

    /// <summary>A full catalog sync found the product missing from its source.</summary>
    Removed,

    /// <summary>Hidden by the tenant's catalog visibility settings (SKU or category).</summary>
    Hidden,

    /// <summary><c>is_active = false</c>.</summary>
    Inactive,

    /// <summary><c>in_stock = false</c> (unknown counts as available).</summary>
    OutOfStock,

    /// <summary>The product the guest is looking at (the request's context product).</summary>
    ContextProduct,

    /// <summary>Already ordered, and not in a consumable category.</summary>
    AlreadyBought,

    /// <summary>The price is above the profile budget.</summary>
    OverBudget,

    /// <summary>The price is below the profile budget.</summary>
    UnderBudget,

    /// <summary>Matches a profile exclusion (brand, category, SKU or filterable attribute).</summary>
    Excluded,

    /// <summary>The product lists sizes and none of them is one the guest wears.</summary>
    SizeUnavailable,

    /// <summary>The item's kind is not one the slot recommends (<see cref="RecommendationSettings.Kinds"/>).</summary>
    WrongKind,

    /// <summary>The item is not related to the context item through the slot's <see cref="RecommendationSettings.ContextRelation"/>.</summary>
    Unrelated,

    /// <summary>A fired fact rule requires an attribute value the item does not have (T3c.5).</summary>
    RuleRequired,

    /// <summary>A fired fact rule excludes the item (an attribute value, or the item it names).</summary>
    RuleExcluded,
}

/// <summary>A filter decision: the code plus a human-readable detail for the playground, e.g. <c>brand = Nike</c>.</summary>
public sealed record FilterReason(FilterReasonCode Code, string Detail);

/// <summary>A candidate the hard filters removed, with the first reason that applied.</summary>
public sealed record FilteredOutItem(ProductSnapshot Product, CandidateSource Sources, FilterReason Reason);

/// <summary>One hard filter. Returns null to keep the product, or the reason to drop it.</summary>
public interface IHardFilter
{
    FilterReason? Check(ProductSnapshot product, FilterContext context);
}

/// <summary>Everything the filters need for one request, prepared once (sets and the usable exclusions).</summary>
public sealed class FilterContext
{
    public FilterContext(Guid tenantId, GuestProfile? profile, string? contextSku, RecommendationSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        TenantId = tenantId;
        Filters = profile?.Filters ?? ProfileFilters.None;
        ContextSku = string.IsNullOrWhiteSpace(contextSku) ? null : contextSku.Trim();
        Settings = settings;
        FilterableAttributes = new HashSet<string>(settings.FilterableAttributes, StringComparer.OrdinalIgnoreCase);
        HiddenSkus = new HashSet<string>(settings.HiddenSkus, StringComparer.Ordinal);
        HiddenCategories = new HashSet<string>(settings.HiddenCategories.Select(c => c.Trim()), StringComparer.OrdinalIgnoreCase);
        ConsumableCategories = new HashSet<string>(settings.ConsumableCategories.Select(c => c.Trim()), StringComparer.OrdinalIgnoreCase);
        AlreadyBought = new HashSet<string>(Filters.AlreadyBought, StringComparer.Ordinal);
        Exclusions = [.. Filters.Exclusions.Where(e => !string.IsNullOrWhiteSpace(e.Value) && IsUsableField(e.Field))];
        Kinds = new HashSet<string>(settings.Kinds.Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => k.Trim()), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The kinds the slot recommends; empty for every kind.</summary>
    public IReadOnlySet<string> Kinds { get; }

    public Guid TenantId { get; }

    public ProfileFilters Filters { get; }

    public string? ContextSku { get; }

    public RecommendationSettings Settings { get; }

    public IReadOnlySet<string> FilterableAttributes { get; }

    public IReadOnlySet<string> HiddenSkus { get; }

    public IReadOnlySet<string> HiddenCategories { get; }

    public IReadOnlySet<string> ConsumableCategories { get; }

    public IReadOnlySet<string> AlreadyBought { get; }

    /// <summary>The profile exclusions on promoted fields or filterable attributes; others are ignored.</summary>
    public IReadOnlyList<Exclusion> Exclusions { get; }

    /// <summary>Promoted fields always; attributes only when configured as filterable (ADR-0014).</summary>
    public bool IsUsableField(string field) =>
        !string.IsNullOrWhiteSpace(field) && (ProductMatcher.IsPromotedField(field) || FilterableAttributes.Contains(field));
}

/// <summary>Tenant catalog visibility: right tenant, not removed from the source, not hidden by configuration.</summary>
public sealed class VisibilityFilter : IHardFilter
{
    public FilterReason? Check(ProductSnapshot product, FilterContext context)
    {
        if (product.TenantId != context.TenantId)
        {
            return new(FilterReasonCode.OtherTenant, $"tenant {product.TenantId:D}");
        }

        if (product.RemovedAt is { } removed)
        {
            return new(FilterReasonCode.Removed, $"removed from source at {removed.ToString("O", CultureInfo.InvariantCulture)}");
        }

        if (context.HiddenSkus.Contains(product.Sku))
        {
            return new(FilterReasonCode.Hidden, $"sku {product.Sku} is hidden");
        }

        foreach (var category in product.Categories)
        {
            if (context.HiddenCategories.Contains(category.Trim()))
            {
                return new(FilterReasonCode.Hidden, $"category {category.Trim()} is hidden");
            }
        }

        return null;
    }
}

/// <summary>Keeps only the item kinds the slot recommends; a slot without kinds keeps every item.</summary>
public sealed class KindFilter : IHardFilter
{
    public FilterReason? Check(ProductSnapshot product, FilterContext context)
    {
        if (context.Kinds.Count == 0 || (product.Kind is { } kind && context.Kinds.Contains(kind.Trim())))
        {
            return null;
        }

        return new(FilterReasonCode.WrongKind, $"kind {product.Kind ?? "(none)"} is not {string.Join(" or ", context.Kinds.Order(StringComparer.Ordinal))}");
    }
}

/// <summary>
/// For a slot with a <see cref="RecommendationSettings.ContextRelation"/> and a request with a context item: keeps only
/// items whose relation attribute holds the context item's id (one value or one of several; ignoring case). Without a
/// context the slot is not restricted.
/// </summary>
public sealed class ContextRelationFilter : IHardFilter
{
    public FilterReason? Check(ProductSnapshot product, FilterContext context)
    {
        if (context.Settings.ContextRelation is not { Length: > 0 } relation || context.ContextSku is not { } contextSku)
        {
            return null;
        }

        foreach (var value in product.AttributeValues(relation))
        {
            if (string.Equals(value.Trim(), contextSku, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
        }

        return new(FilterReasonCode.Unrelated, $"{relation} is not {contextSku}");
    }
}

/// <summary>Drops products marked inactive; unknown counts as active.</summary>
public sealed class ActiveFilter : IHardFilter
{
    public FilterReason? Check(ProductSnapshot product, FilterContext context) =>
        product.IsActive == false ? new(FilterReasonCode.Inactive, "is_active = false") : null;
}

/// <summary>Drops products known to be out of stock; unknown (null) counts as available.</summary>
public sealed class InStockFilter : IHardFilter
{
    public FilterReason? Check(ProductSnapshot product, FilterContext context) =>
        product.InStock == false ? new(FilterReasonCode.OutOfStock, "in_stock = false") : null;
}

/// <summary>Never recommends the product the guest is looking at.</summary>
public sealed class ContextProductFilter : IHardFilter
{
    public FilterReason? Check(ProductSnapshot product, FilterContext context) =>
        context.ContextSku is { } sku && string.Equals(product.Sku, sku, StringComparison.Ordinal)
            ? new(FilterReasonCode.ContextProduct, $"sku {sku} is the context product")
            : null;
}

/// <summary>Drops SKUs the guest already bought, unless a category of the product is consumable.</summary>
public sealed class AlreadyBoughtFilter : IHardFilter
{
    public FilterReason? Check(ProductSnapshot product, FilterContext context)
    {
        if (!context.Settings.ExcludeAlreadyBought || !context.AlreadyBought.Contains(product.Sku))
        {
            return null;
        }

        foreach (var category in product.Categories)
        {
            if (context.ConsumableCategories.Contains(category.Trim()))
            {
                return null;
            }
        }

        return new(FilterReasonCode.AlreadyBought, $"sku {product.Sku} already ordered");
    }
}

/// <summary>
/// Keeps the effective price (sale price, else list price) within the profile budget. An unknown price passes, and so
/// does a product whose currency differs from the budget's (no conversion).
/// </summary>
public sealed class BudgetFilter : IHardFilter
{
    public FilterReason? Check(ProductSnapshot product, FilterContext context)
    {
        if (context.Filters.Budget is not { } budget || product.EffectivePrice is not { } price)
        {
            return null;
        }

        if (budget.Currency is { } wanted && product.Currency is { } actual
            && !string.Equals(wanted.Trim(), actual.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (budget.Max is { } max && price > max)
        {
            return new(FilterReasonCode.OverBudget, $"price {Format(price)} > budget max {Format(max)}");
        }

        if (budget.Min is { } min && price < min)
        {
            return new(FilterReasonCode.UnderBudget, $"price {Format(price)} < budget min {Format(min)}");
        }

        return null;
    }

    private static string Format(decimal value) => value.ToString("0.##", CultureInfo.InvariantCulture);
}

/// <summary>Drops products matching any usable profile exclusion (see <see cref="FilterContext.Exclusions"/>).</summary>
public sealed class ExclusionFilter : IHardFilter
{
    public FilterReason? Check(ProductSnapshot product, FilterContext context)
    {
        foreach (var exclusion in context.Exclusions)
        {
            if (ProductMatcher.Match(product, exclusion.Field, exclusion.Value) is { } matched)
            {
                return new(FilterReasonCode.Excluded, $"{exclusion.Field} = {matched}");
            }
        }

        return null;
    }
}

/// <summary>
/// The fired fact rules' hard effects (T3c.5), for items of the kinds each effect applies to: <c>require</c> drops an
/// item whose attribute does not match, <c>exclude</c> one whose attribute matches, <c>excludeNamedItem</c> the item
/// the fact names ("visited Bali"). The detail names the rule.
/// </summary>
public sealed class FactRuleFilter : IHardFilter
{
    public FilterReason? Check(ProductSnapshot product, FilterContext context)
    {
        foreach (var rule in context.Filters.Rules)
        {
            foreach (var effect in rule.Effects)
            {
                if (!effect.AppliesTo(product.Kind))
                {
                    continue;
                }

                switch (effect.Type)
                {
                    case FactRuleEffectType.Require when !effect.Matches(product):
                        return new(FilterReasonCode.RuleRequired, $"rule {rule.RuleId}: needs {effect.Attribute} = {effect.Value}");
                    case FactRuleEffectType.Exclude when effect.Matches(product):
                        return new(FilterReasonCode.RuleExcluded, $"rule {rule.RuleId}: {effect.Attribute} = {effect.Value}");
                    case FactRuleEffectType.ExcludeNamedItem when effect.Names(product):
                        return new(FilterReasonCode.RuleExcluded, $"rule {rule.RuleId}: named in \"{effect.Value}\"");
                }
            }
        }

        return null;
    }
}

/// <summary>
/// When the product lists sizes (any of <see cref="RecommendationSettings.SizeAttributes"/>) and the guest has sizes
/// that apply to it (no category, or one of the product's categories), at least one must match. A product without
/// sizes, or a guest without applicable sizes, passes.
/// </summary>
public sealed class SizeFilter : IHardFilter
{
    public FilterReason? Check(ProductSnapshot product, FilterContext context)
    {
        var wanted = context.Filters.Sizes;
        if (wanted.Count == 0)
        {
            return null;
        }

        List<string>? available = null;
        foreach (var attribute in context.Settings.SizeAttributes)
        {
            var values = product.AttributeValues(attribute);
            if (values.Count > 0)
            {
                (available ??= []).AddRange(values);
            }
        }

        if (available is null)
        {
            return null;
        }

        List<string>? applicable = null;
        foreach (var size in wanted)
        {
            if (string.IsNullOrWhiteSpace(size.Value)
                || (size.Category is { } category && ProductMatcher.Match(product, ProductFields.Category, category) is null))
            {
                continue;
            }

            if (available.Exists(a => ProductMatcher.Same(a, size.Value.AsSpan().Trim())))
            {
                return null;
            }

            (applicable ??= []).Add(size.Value.Trim());
        }

        return applicable is null
            ? null
            : new(FilterReasonCode.SizeUnavailable, $"sizes {string.Join(", ", available)}; guest wears {string.Join(", ", applicable)}");
    }
}

/// <summary>The hard filters in the order they run; a product is dropped with the first reason that applies.</summary>
public static class HardFilters
{
    public static IReadOnlyList<IHardFilter> Default { get; } =
    [
        new VisibilityFilter(),
        new KindFilter(),
        new ActiveFilter(),
        new InStockFilter(),
        new ContextProductFilter(),
        new ContextRelationFilter(),
        new AlreadyBoughtFilter(),
        new BudgetFilter(),
        new ExclusionFilter(),
        new FactRuleFilter(),
        new SizeFilter(),
    ];

    /// <summary>The first reason to drop the product, or null to keep it.</summary>
    public static FilterReason? Check(ProductSnapshot product, FilterContext context, IReadOnlyList<IHardFilter>? filters = null)
    {
        filters ??= Default;
        for (var i = 0; i < filters.Count; i++)
        {
            if (filters[i].Check(product, context) is { } reason)
            {
                return reason;
            }
        }

        return null;
    }
}
