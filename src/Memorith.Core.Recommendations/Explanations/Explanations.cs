using System.Text;

namespace Memorith.Core.Recommendations;

/// <summary>
/// Why an item is recommended, built from a template (no LLM). <see cref="TemplateKey"/> and
/// <see cref="Arguments"/> let a front end localize it; <see cref="Text"/> is the rendered default (English, or the
/// tenant's template override).
/// </summary>
/// <param name="Factor">The score factor that contributed most, or null for the default explanation.</param>
public sealed record Explanation(
    string TemplateKey,
    IReadOnlyDictionary<string, string> Arguments,
    ScoreFactor? Factor,
    string Text);

/// <summary>The explanation template keys and their built-in English texts. Placeholders are <c>{name}</c>.</summary>
public static class ExplanationTemplates
{
    /// <summary>An affinity from a fact. Arguments: <c>value</c> (the fact's label or the matched value).</summary>
    public const string Preference = "reason.preference";

    /// <summary>A behaviour brand affinity. Arguments: <c>brand</c>.</summary>
    public const string Brand = "reason.brand";

    /// <summary>A behaviour category affinity. Arguments: <c>category</c>.</summary>
    public const string Category = "reason.category";

    /// <summary>A behaviour affinity for the product itself. Arguments: <c>product</c>.</summary>
    public const string Product = "reason.product";

    /// <summary>A price band affinity. Arguments: <c>band</c>.</summary>
    public const string PriceBand = "reason.price_band";

    /// <summary>A behaviour affinity on a filterable attribute. Arguments: <c>attribute</c>, <c>value</c>.</summary>
    public const string Attribute = "reason.attribute";

    /// <summary>Vector similarity to the profile.</summary>
    public const string Similar = "reason.similar";

    /// <summary>Co-purchased with the context product. Arguments: <c>product</c>.</summary>
    public const string BoughtTogether = "reason.bought_together";

    /// <summary>Co-purchased with a product from the guest's orders. Arguments: <c>product</c>.</summary>
    public const string ComplementsOrder = "reason.complements_order";

    /// <summary>Co-purchase without a known anchor product.</summary>
    public const string FrequentlyBought = "reason.frequently_bought";

    /// <summary>Recently published.</summary>
    public const string New = "reason.new";

    /// <summary>Popular in the tenant.</summary>
    public const string Popular = "reason.popular";

    /// <summary>A business boost.</summary>
    public const string Featured = "reason.featured";

    /// <summary>Nothing contributed (e.g. all weights zero).</summary>
    public const string Default = "reason.default";

    /// <summary>
    /// A fact rule boost (T3c.5) without an explanation key of its own. Arguments: <c>label</c> (the rule's label),
    /// <c>value</c> (the fact value that fired it).
    /// </summary>
    public const string Rule = "reason.rule";

    public static IReadOnlyDictionary<string, string> Defaults { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [Preference] = "Because you prefer {value}",
        [Brand] = "Because you like {brand}",
        [Category] = "Because you often shop {category}",
        [Product] = "Because you showed interest in {product}",
        [PriceBand] = "In your usual price range",
        [Attribute] = "Because you like {value}",
        [Similar] = "Matches your taste",
        [BoughtTogether] = "Often bought together with {product}",
        [ComplementsOrder] = "Goes well with {product} from your orders",
        [FrequentlyBought] = "Often bought together",
        [New] = "New arrival",
        [Popular] = "Popular right now",
        [Featured] = "Featured",
        [Default] = "Recommended for you",
        [Rule] = "{label}",
    };

    /// <summary>
    /// Renders a template: the override for <paramref name="key"/> if any, else the default, else the key itself.
    /// <c>{name}</c> is replaced by the argument; unknown placeholders are left as they are.
    /// </summary>
    public static string Render(string key, IReadOnlyDictionary<string, string> arguments, IReadOnlyDictionary<string, string>? overrides = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(arguments);
        var template = overrides is not null && overrides.TryGetValue(key, out var custom) ? custom
            : Defaults.TryGetValue(key, out var builtIn) ? builtIn
            : key;

        if (arguments.Count == 0 || !template.Contains('{', StringComparison.Ordinal))
        {
            return template;
        }

        var text = new StringBuilder(template.Length + 32);
        var i = 0;
        while (i < template.Length)
        {
            var open = template.IndexOf('{', i);
            var close = open < 0 ? -1 : template.IndexOf('}', open + 1);
            if (close < 0)
            {
                text.Append(template, i, template.Length - i);
                break;
            }

            text.Append(template, i, open - i);
            var name = template.Substring(open + 1, close - open - 1);
            if (arguments.TryGetValue(name, out var value))
            {
                text.Append(value);
            }
            else
            {
                text.Append(template, open, close - open + 1);
            }

            i = close + 1;
        }

        return text.ToString();
    }
}

/// <summary>Picks the explanation from the factor with the highest positive contribution.</summary>
public static class ExplanationBuilder
{
    private static readonly IReadOnlyDictionary<string, string> NoArguments = new Dictionary<string, string>();

    public static Explanation Build(Candidate candidate, ScoreBreakdown score, string? contextSku, RecommendationSettings settings)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(score);
        ArgumentNullException.ThrowIfNull(settings);

        ScoreComponent? best = null;
        foreach (var component in score.Components)
        {
            if (component.Contribution > 0 && (best is null || component.Contribution > best.Contribution))
            {
                best = component;
            }
        }

        var (key, arguments) = best is null
            ? (ExplanationTemplates.Default, NoArguments)
            : For(best.Factor, candidate, score, contextSku);

        return new Explanation(key, arguments, best?.Factor, ExplanationTemplates.Render(key, arguments, settings.ExplanationTemplates));
    }

    private static (string Key, IReadOnlyDictionary<string, string> Arguments) For(
        ScoreFactor factor, Candidate candidate, ScoreBreakdown score, string? contextSku) => factor switch
    {
        ScoreFactor.Affinity when score.TopAffinity is { } top => ForAffinity(top, candidate.Product),
        ScoreFactor.CoPurchase => candidate.CoPurchaseAnchor switch
        {
            null => (ExplanationTemplates.FrequentlyBought, NoArguments),
            var anchor when contextSku is not null && string.Equals(anchor.Sku, contextSku.Trim(), StringComparison.Ordinal) =>
                (ExplanationTemplates.BoughtTogether, Args("product", anchor.DisplayName)),
            var anchor => (ExplanationTemplates.ComplementsOrder, Args("product", anchor.DisplayName)),
        },
        ScoreFactor.VectorSimilarity => (ExplanationTemplates.Similar, NoArguments),
        ScoreFactor.Recency => (ExplanationTemplates.New, NoArguments),
        ScoreFactor.Popularity => (ExplanationTemplates.Popular, NoArguments),
        ScoreFactor.Boost => (ExplanationTemplates.Featured, NoArguments),
        ScoreFactor.Rules when score.FiredRules.Count > 0 => ForRule(score.FiredRules[0].Rule),
        _ => (ExplanationTemplates.Default, NoArguments),
    };

    /// <summary>The strongest fired rule's explanation key, with its label and the fact value that fired it.</summary>
    private static (string, IReadOnlyDictionary<string, string>) ForRule(ProfileRule rule)
    {
        var arguments = new Dictionary<string, string>(StringComparer.Ordinal) { ["label"] = rule.Label };
        if (rule.Value is { Length: > 0 } value)
        {
            arguments["value"] = value;
        }

        return (rule.ExplanationKey, arguments);
    }

    private static (string, IReadOnlyDictionary<string, string>) ForAffinity(AffinityMatch match, ProductSnapshot product)
    {
        var affinity = match.Affinity;
        if (affinity.Origin == AffinityOrigin.Fact)
        {
            return (ExplanationTemplates.Preference, Args("value", affinity.Label ?? match.MatchedValue));
        }

        var field = affinity.Field;
        if (Is(field, ProductFields.Brand))
        {
            return (ExplanationTemplates.Brand, Args("brand", match.MatchedValue));
        }

        if (Is(field, ProductFields.Category) || Is(field, "categories"))
        {
            return (ExplanationTemplates.Category, Args("category", match.MatchedValue));
        }

        if (Is(field, ProductFields.Sku))
        {
            return (ExplanationTemplates.Product, Args("product", product.DisplayName));
        }

        if (Is(field, ProductFields.PriceBand))
        {
            return (ExplanationTemplates.PriceBand, Args("band", match.MatchedValue));
        }

        return (ExplanationTemplates.Attribute, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["attribute"] = field,
            ["value"] = affinity.Label ?? match.MatchedValue,
        });
    }

    private static Dictionary<string, string> Args(string name, string value) =>
        new(StringComparer.Ordinal) { [name] = value };

    private static bool Is(string field, string name) => string.Equals(field, name, StringComparison.OrdinalIgnoreCase);
}
