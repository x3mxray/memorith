using Memorith.Core.Catalog;
using Memorith.Core.Verticals;

namespace Memorith.Core.Recommendations;

/// <summary>
/// The <c>Recommendations</c> configuration section. Hosts bind it (the library has no configuration dependency) and
/// resolve effective <see cref="RecommendationSettings"/> per tenant and slot. Every value is optional; a more
/// specific level overrides a less specific one, in this order:
/// <code>
/// Defaults → Slots[slot] → Tenants[tenantId].Defaults → Tenants[tenantId].Slots[slot]
/// </code>
/// Scalars override when set. A list overrides when it is non-empty (configuration binding appends to lists, so
/// lists are never pre-filled). Explanation templates merge by key.
/// </summary>
public sealed class RecommendationOptions
{
    public const string SectionName = "Recommendations";

    public SlotOptions Defaults { get; set; } = new();

    /// <summary>Per slot (<c>home</c>, <c>pdp</c>, <c>cart</c>, ...), for every tenant.</summary>
    public Dictionary<string, SlotOptions> Slots { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Per tenant, keyed by tenant id.</summary>
    public Dictionary<string, TenantRecommendationOptions> Tenants { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The effective settings for a tenant and slot. <paramref name="catalogFilterableAttributes"/> (normally
    /// <c>Catalog:FilterableAttributes</c>) applies when no level sets <see cref="SlotOptions.FilterableAttributes"/>.
    /// <paramref name="packExplanations"/> (the tenant's vertical pack texts) are the base explanation templates, under
    /// every configured level.
    /// </summary>
    public RecommendationSettings Resolve(
        Guid tenantId,
        string slot,
        IReadOnlyList<string>? catalogFilterableAttributes = null,
        IReadOnlyDictionary<string, string>? packExplanations = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(slot);
        var levels = new List<SlotOptions> { Defaults };
        if (Slots.TryGetValue(slot, out var slotOptions))
        {
            levels.Add(slotOptions);
        }

        if (Tenants.TryGetValue(tenantId.ToString("D"), out var tenant))
        {
            levels.Add(tenant.Defaults);
            if (tenant.Slots.TryGetValue(slot, out var tenantSlot))
            {
                levels.Add(tenantSlot);
            }
        }

        var settings = RecommendationSettings.Default;
        if (catalogFilterableAttributes is { Count: > 0 })
        {
            settings = settings with { FilterableAttributes = [.. catalogFilterableAttributes] };
        }

        if (packExplanations is { Count: > 0 })
        {
            settings = settings with { ExplanationTemplates = new Dictionary<string, string>(packExplanations, StringComparer.Ordinal) };
        }

        foreach (var level in levels)
        {
            settings = level.ApplyTo(settings);
        }

        settings.Validate();
        return settings;
    }
}

/// <summary>One tenant's overrides.</summary>
public sealed class TenantRecommendationOptions
{
    public SlotOptions Defaults { get; set; } = new();

    public Dictionary<string, SlotOptions> Slots { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>One level of overrides; see <see cref="RecommendationSettings"/> for what each value means.</summary>
public sealed class SlotOptions
{
    public WeightOptions Weights { get; set; } = new();

    public CandidateLimitOptions Candidates { get; set; } = new();

    public TimeSpan? RecencyHalfLife { get; set; }

    public int? MaxLimit { get; set; }

    public bool? ExcludeAlreadyBought { get; set; }

    public List<string> ConsumableCategories { get; } = [];

    public List<string> HiddenCategories { get; } = [];

    public List<string> HiddenSkus { get; } = [];

    public List<string> FilterableAttributes { get; } = [];

    public List<string> SizeAttributes { get; } = [];

    public List<BoostRuleOptions> Boosts { get; } = [];

    public RerankOptions Rerank { get; set; } = new();

    /// <summary>Explanation template overrides by key.</summary>
    public Dictionary<string, string> Explanations { get; } = new(StringComparer.Ordinal);

    /// <summary>The item kinds the slot recommends (see <see cref="RecommendationSettings.Kinds"/>).</summary>
    public List<string> Kinds { get; } = [];

    /// <summary>The attribute linking items to the context item (see <see cref="RecommendationSettings.ContextRelation"/>).</summary>
    public string? ContextRelation { get; set; }

    internal RecommendationSettings ApplyTo(RecommendationSettings s)
    {
        var w = s.Weights;
        var c = s.Candidates;
        var templates = s.ExplanationTemplates;
        if (Explanations.Count > 0)
        {
            var merged = new Dictionary<string, string>(templates, StringComparer.Ordinal);
            foreach (var (key, value) in Explanations)
            {
                merged[key] = value;
            }

            templates = merged;
        }

        return s with
        {
            Weights = new ScoringWeights(
                Weights.VectorSimilarity ?? w.VectorSimilarity,
                Weights.Affinity ?? w.Affinity,
                Weights.CoPurchase ?? w.CoPurchase,
                Weights.Recency ?? w.Recency,
                Weights.Popularity ?? w.Popularity,
                Weights.Boost ?? w.Boost,
                Weights.Rules ?? w.Rules),
            Candidates = new CandidateLimits(
                Candidates.Vector ?? c.Vector,
                Candidates.CoPurchase ?? c.CoPurchase,
                Candidates.Category ?? c.Category,
                Candidates.Popular ?? c.Popular,
                Candidates.Related ?? c.Related),
            RecencyHalfLife = RecencyHalfLife ?? s.RecencyHalfLife,
            MaxLimit = MaxLimit ?? s.MaxLimit,
            ExcludeAlreadyBought = ExcludeAlreadyBought ?? s.ExcludeAlreadyBought,
            ConsumableCategories = Pick(ConsumableCategories, s.ConsumableCategories),
            HiddenCategories = Pick(HiddenCategories, s.HiddenCategories),
            HiddenSkus = Pick(HiddenSkus, s.HiddenSkus),
            FilterableAttributes = Pick(FilterableAttributes, s.FilterableAttributes),
            SizeAttributes = Pick(SizeAttributes, s.SizeAttributes),
            Boosts = Boosts.Count > 0 ? [.. Boosts.Select(b => new BoostRule(b.Field, b.Value, b.Boost))] : s.Boosts,
            Rerank = new RerankSettings(Rerank.Enabled ?? s.Rerank.Enabled, Rerank.TopN ?? s.Rerank.TopN),
            ExplanationTemplates = templates,
            Kinds = Kinds.Count > 0 ? [.. Kinds.Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => k.Trim().ToLowerInvariant())] : s.Kinds,
            ContextRelation = string.IsNullOrWhiteSpace(ContextRelation) ? s.ContextRelation : ContextRelation.Trim(),
        };
    }

    private static IReadOnlyList<string> Pick(List<string> own, IReadOnlyList<string> inherited) =>
        own.Count > 0 ? [.. own] : inherited;
}

public sealed class WeightOptions
{
    public double? VectorSimilarity { get; set; }

    public double? Affinity { get; set; }

    public double? CoPurchase { get; set; }

    public double? Recency { get; set; }

    public double? Popularity { get; set; }

    public double? Boost { get; set; }

    public double? Rules { get; set; }
}

public sealed class CandidateLimitOptions
{
    public int? Vector { get; set; }

    public int? CoPurchase { get; set; }

    public int? Category { get; set; }

    public int? Popular { get; set; }

    public int? Related { get; set; }
}

public sealed class BoostRuleOptions
{
    public string Field { get; set; } = string.Empty;

    public string Value { get; set; } = string.Empty;

    public double Boost { get; set; }
}

/// <summary>
/// Rerank opt-in for a slot. T3.6 decides how this relates to <c>Ai:Roles:Rerank:EnabledSlots</c> (for example by
/// setting <see cref="Enabled"/> from it); without a registered reranker the setting has no effect.
/// </summary>
public sealed class RerankOptions
{
    public bool? Enabled { get; set; }

    public int? TopN { get; set; }
}

/// <summary>Resolves the effective settings for a tenant and slot.</summary>
public interface IRecommendationSettingsProvider
{
    RecommendationSettings Get(Guid tenantId, string slot);
}

/// <summary>
/// Resolves settings from the current options on every call (pass <c>() =&gt; monitor.CurrentValue</c> so
/// configuration reloads apply). Filterable attributes fall back to <see cref="CatalogOptions.FilterableAttributes"/>;
/// explanation templates start from the tenant's vertical pack (<paramref name="packs"/>), when given.
/// </summary>
public sealed class OptionsRecommendationSettingsProvider(
    Func<RecommendationOptions> recommendations,
    Func<CatalogOptions>? catalog = null,
    IVerticalPackProvider? packs = null) : IRecommendationSettingsProvider
{
    public RecommendationSettings Get(Guid tenantId, string slot) =>
        recommendations().Resolve(tenantId, slot, catalog?.Invoke().FilterableAttributes, packs?.Get(tenantId).Explanations);
}
