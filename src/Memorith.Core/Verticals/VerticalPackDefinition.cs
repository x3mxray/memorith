namespace Memorith.Core.Verticals;

/// <summary>
/// A vertical pack as written in <c>pack.json</c> and configuration overrides, before validation. Every value is a
/// plain string, list or dictionary so a typo is reported by <see cref="VerticalPackCompiler"/> with the allowed
/// values instead of failing inside the binder. Keyed parts (predicates, fact rules, explanations, aliases, traits)
/// are dictionaries, so configuration can override one entry by its key; lists (phrases, item kinds, attributes,
/// effects) follow configuration's rule of merging by index.
/// </summary>
public sealed class VerticalPackDefinition
{
    public string? Name { get; set; }

    public int Version { get; set; }

    public string? Description { get; set; }

    /// <summary>The prompt fragment's version name (e.g. <c>travel.v1</c>); see <see cref="VerticalPack.PromptFragment"/>.</summary>
    public string? PromptFragment { get; set; }

    /// <summary>The extraction prompt version (e.g. <c>extraction.v3</c>); see <see cref="VerticalPack.ExtractionPrompt"/>.</summary>
    public string? ExtractionPrompt { get; set; }

    /// <summary>The assistant prompt version (e.g. <c>assistant.v1</c>); see <see cref="VerticalPack.AssistantPrompt"/>.</summary>
    public string? AssistantPrompt { get; set; }

    /// <summary>The assistant prompt fragment's version name (e.g. <c>assistant.travel.v1</c>); see <see cref="VerticalPack.AssistantFragment"/>.</summary>
    public string? AssistantFragment { get; set; }

    /// <summary>The Ask prompt version (e.g. <c>ask.v1</c>); see <see cref="VerticalPack.AskPrompt"/>.</summary>
    public string? AskPrompt { get; set; }

    /// <summary>The Ask prompt fragment's version name (e.g. <c>ask.travel.v1</c>); see <see cref="VerticalPack.AskFragment"/>.</summary>
    public string? AskFragment { get; set; }

    /// <summary>Predicates by name.</summary>
    public Dictionary<string, PredicateDefinitionOptions> Predicates { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary><c>drop</c>, <c>context</c> or <c>companion</c>.</summary>
    public string? AboutOthers { get; set; }

    public PackFeatureOptions Features { get; set; } = new();

    public List<string> PreFilterPhrases { get; set; } = [];

    public List<ItemKindOptions> ItemKinds { get; set; } = [];

    /// <summary>Incoming event kind → signal kind name (<c>ORDER</c>, <c>CHECKOUT</c>, ...).</summary>
    public Dictionary<string, string> EventKindAliases { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Fact rules by id.</summary>
    public Dictionary<string, FactRuleOptions> FactRules { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Explanation texts by key.</summary>
    public Dictionary<string, string> Explanations { get; set; } = new(StringComparer.Ordinal);

    /// <summary>CDP traits by key (without the prefix).</summary>
    public Dictionary<string, CdpTraitOptions> CdpTraits { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class PredicateDefinitionOptions
{
    /// <summary><c>positive</c>, <c>negative</c>, <c>state</c>, <c>experienced</c> or <c>neutral</c>.</summary>
    public string? Semantics { get; set; }

    /// <summary>Whether the Extraction model may use the predicate (default true).</summary>
    public bool Extract { get; set; } = true;
}

public sealed class PackFeatureOptions
{
    public bool Budget { get; set; }

    public bool Sizes { get; set; }
}

public sealed class ItemKindOptions
{
    public string? Name { get; set; }

    public List<string> Attributes { get; set; } = [];
}

public sealed class FactRuleOptions
{
    public FactRuleMatchOptions Match { get; set; } = new();

    /// <summary>Further conditions, each met by some fact of the guest.</summary>
    public List<FactRuleMatchOptions> Also { get; set; } = [];

    public List<FactRuleEffectOptions> Effects { get; set; } = [];

    /// <summary>A key of the pack's <see cref="VerticalPackDefinition.Explanations"/>.</summary>
    public string? ExplanationKey { get; set; }

    public string? Label { get; set; }
}

public sealed class FactRuleMatchOptions
{
    public string? Subject { get; set; }

    public string? Predicate { get; set; }

    public string? Semantics { get; set; }

    public List<string> Values { get; set; } = [];

    /// <summary><c>self</c>, <c>companion</c> or <c>other</c>; empty for anyone.</summary>
    public string? About { get; set; }

    public double? AtMost { get; set; }

    public double? AtLeast { get; set; }

    /// <summary><c>hours</c>, or empty for a bare number.</summary>
    public string? Unit { get; set; }
}

public sealed class FactRuleEffectOptions
{
    /// <summary><c>require</c>, <c>exclude</c>, <c>boost</c> or <c>excludeNamedItem</c>.</summary>
    public string? Type { get; set; }

    public string? Attribute { get; set; }

    public string? Value { get; set; }

    /// <summary><c>equals</c> (default) or <c>contains</c>.</summary>
    public string? Comparison { get; set; }

    public double Weight { get; set; }

    public List<string> Kinds { get; set; } = [];
}

public sealed class CdpTraitOptions
{
    /// <summary><c>fact:{subject}</c>, <c>aggregate:{dimension}</c> or <c>profile:{field}</c>.</summary>
    public string? From { get; set; }

    /// <summary><c>latest</c> (default) or <c>top</c>.</summary>
    public string? Reduce { get; set; }

    public int Top { get; set; } = 3;

    /// <summary><c>string</c> (default), <c>number</c>, <c>boolean</c>, <c>date</c> or <c>list</c>.</summary>
    public string? Type { get; set; }

    /// <summary>
    /// Optional, for <c>fact:</c> traits: the values the trait may carry, e.g. <c>["solo", "couple", "family", "friends"]</c>.
    /// The fact's value becomes the first of them it contains as a whole word ("family 2+2" → <c>family</c>); a value
    /// with none of them is left out.
    /// </summary>
    public List<string>? Values { get; set; }
}
