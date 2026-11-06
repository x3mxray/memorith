using System.Text.RegularExpressions;

namespace Memorith.Infrastructure.Recommendations;

/// <summary>
/// The <c>Recommendation:Session</c> section: the session cache of recommendation lists (ADR-0011) and the read path
/// around it (architecture §5.2 step 6 and §5.3). Read by the API (inline compute on a miss) and by the
/// Recommendation worker (warm-up), so both must agree.
/// </summary>
public sealed class RecommendationSessionOptions
{
    public const string SectionName = "Recommendation:Session";

    /// <summary>The longest <see cref="Ttl"/> accepted (architecture §5.2: "configurable up to 24 h").</summary>
    public static readonly TimeSpan MaxTtl = TimeSpan.FromHours(24);

    /// <summary>Slots warmed up when <see cref="Slots"/> is empty.</summary>
    public static readonly IReadOnlyList<string> DefaultSlots = ["home", "pdp", "cart"];

    /// <summary>
    /// Sliding lifetime of a guest's list per slot: the entry lives at least <c>Ttl − RefreshAfter</c> and at most
    /// <c>Ttl</c> after its last use. Default 30 min, at most 24 h.
    /// </summary>
    public TimeSpan Ttl { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// HybridCache has no sliding expiry, so a hit on an entry last written more than this long ago writes it again
    /// with a fresh <see cref="Ttl"/> (at most one L2 write per entry per <see cref="RefreshAfter"/> and pod). Must be
    /// shorter than <see cref="Ttl"/>.
    /// </summary>
    public TimeSpan RefreshAfter { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Hard cap on how long a list is served, however often it is used: an older entry is recomputed (a busy
    /// session cannot keep a list forever). Default 24 h.
    /// </summary>
    public TimeSpan MaxAge { get; set; } = TimeSpan.FromHours(24);

    /// <summary>
    /// How many ranked items a cached list keeps (capped by the slot's <c>MaxLimit</c>). More than a page, so items the
    /// live filter drops (out of stock, price change) leave enough to fill <c>limit</c>.
    /// </summary>
    public int CachedItems { get; set; } = 50;

    /// <summary>The slots warmed up on <c>SessionStarted</c>; empty means <see cref="DefaultSlots"/>.</summary>
    public List<string> Slots { get; } = [];

    /// <summary>Co-purchase neighbours of the <c>context</c> product blended into a response.</summary>
    public int ContextNeighbours { get; set; } = 20;

    /// <summary>
    /// A context neighbour adds <c>ContextWeight × co-purchase weight</c> (0..1) to its score; engine scores are about
    /// 0..1 with the default weights, so 0.5 puts a strong neighbour among the top items.
    /// </summary>
    public double ContextWeight { get; set; } = 0.5;

    /// <summary>Lifetime of a tenant's cached popular list per scope (the no-profile and degraded fallback).</summary>
    public TimeSpan PopularTtl { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Time budget of an inline engine run on a cache miss. When it runs out the response falls back to popular
    /// items (<c>degraded</c>) and nothing is cached. Warm-up has no such budget.
    /// </summary>
    public TimeSpan InlineTimeout { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>The guest's most recent orders (already-bought SKUs) used as co-purchase anchors.</summary>
    public int MaxOrderAnchors { get; set; } = 20;

    /// <summary>The guest's top category affinities turned into <c>popular_items</c> category scopes.</summary>
    public int MaxCategoryScopes { get; set; } = 3;

    public IReadOnlyList<string> EffectiveSlots => Slots.Count > 0 ? Slots : DefaultSlots;

    internal bool IsValid(out string error)
    {
        error = string.Empty;
        if (Ttl <= TimeSpan.Zero || Ttl > MaxTtl)
        {
            error = "Ttl must be positive and at most 24 hours.";
        }
        else if (RefreshAfter <= TimeSpan.Zero || RefreshAfter >= Ttl)
        {
            error = "RefreshAfter must be positive and shorter than Ttl.";
        }
        else if (MaxAge <= TimeSpan.Zero || PopularTtl <= TimeSpan.Zero || InlineTimeout <= TimeSpan.Zero)
        {
            error = "MaxAge, PopularTtl and InlineTimeout must be positive.";
        }
        else if (CachedItems < 1 || ContextNeighbours < 0 || MaxOrderAnchors < 0 || MaxCategoryScopes < 0)
        {
            error = "CachedItems must be at least 1; ContextNeighbours, MaxOrderAnchors and MaxCategoryScopes not negative.";
        }
        else if (!double.IsFinite(ContextWeight) || ContextWeight < 0)
        {
            error = "ContextWeight must be a finite number ≥ 0.";
        }
        else if (Slots.FirstOrDefault(s => !RecommendationSlots.TryNormalize(s, out _)) is { } bad)
        {
            error = $"Slot '{bad}' is not a valid slot name ({RecommendationSlots.Rule}).";
        }

        return error.Length == 0;
    }
}

/// <summary>The <c>Recommendation:WarmUp</c> section: the Recommendation role's session warm-up (Workers only).</summary>
public sealed class RecommendationWarmUpOptions
{
    public const string SectionName = "Recommendation:WarmUp";

    /// <summary>Whether this Workers process handles <c>SessionStarted</c>. Default true.</summary>
    public bool Enabled { get; set; } = true;
}

/// <summary>Slot names (<c>home</c>, <c>pdp</c>, <c>cart</c>, ...): they are part of cache keys, so they are restricted.</summary>
public static partial class RecommendationSlots
{
    public const string Rule = "1–32 characters: lower-case letters, digits, '-' and '_', starting with a letter or digit";

    /// <summary>Lower-cases and validates a slot name.</summary>
    public static bool TryNormalize(string? slot, out string normalized)
    {
        normalized = slot?.Trim().ToLowerInvariant() ?? string.Empty;
        return SlotPattern().IsMatch(normalized);
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,31}$", RegexOptions.CultureInvariant)]
    private static partial Regex SlotPattern();
}
