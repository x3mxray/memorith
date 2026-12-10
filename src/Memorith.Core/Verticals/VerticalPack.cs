using Memorith.Core.Signals;

namespace Memorith.Core.Verticals;

/// <summary>
/// A vertical pack (ADR-0015, architecture §3): everything that depends on the business, as one named and versioned
/// bundle selected per tenant. Code knows only the meanings (<see cref="PredicateSemantics"/>, <see cref="AboutPolicy"/>,
/// rule effects); the names and texts come from the pack. Built and validated by <see cref="VerticalPackCompiler"/>;
/// read through <see cref="IVerticalPackProvider"/>.
/// </summary>
public sealed class VerticalPack
{
    internal VerticalPack(
        string name,
        int version,
        string? description,
        string? promptFragment,
        string extractionPrompt,
        string assistantPrompt,
        string? assistantFragment,
        string askPrompt,
        string? askFragment,
        PredicateVocabulary predicates,
        AboutPolicy aboutOthers,
        PackFeatures features,
        IReadOnlyList<string> preFilterPhrases,
        IReadOnlyList<ItemKind> itemKinds,
        IReadOnlyDictionary<string, SignalKind> eventKindAliases,
        IReadOnlyList<FactRule> factRules,
        IReadOnlyDictionary<string, string> explanations,
        IReadOnlyList<CdpTrait> cdpTraits)
    {
        Name = name;
        Version = version;
        Description = description;
        PromptFragment = promptFragment;
        ExtractionPrompt = extractionPrompt;
        AssistantPrompt = assistantPrompt;
        AssistantFragment = assistantFragment;
        AskPrompt = askPrompt;
        AskFragment = askFragment;
        Predicates = predicates;
        AboutOthers = aboutOthers;
        Features = features;
        PreFilterPhrases = preFilterPhrases;
        ItemKinds = itemKinds;
        EventKindAliases = eventKindAliases;
        FactRules = factRules;
        Explanations = explanations;
        CdpTraits = cdpTraits;
    }

    /// <summary>The pack's name (<c>retail</c>, <c>travel</c>, or a custom pack's folder name).</summary>
    public string Name { get; }

    public int Version { get; }

    /// <summary>A short description of the site and what the facts are used for (for people; the prompt uses the fragment).</summary>
    public string? Description { get; }

    /// <summary>
    /// The prompt fragment's version name (e.g. <c>travel.v1</c>, the file <c>Ai/Prompts/verticals/travel.v1.md</c>),
    /// inserted into the extraction template from <c>extraction.v3</c> on. Null for a pack whose extraction prompt
    /// takes no fragment (<c>extraction.v2</c> and earlier).
    /// </summary>
    public string? PromptFragment { get; }

    /// <summary>
    /// The extraction prompt version the pack's tenants use (default <see cref="VerticalPackCompiler.DefaultExtractionPrompt"/>).
    /// A per-pack setting, so a pack can move to a new prompt (or back) by configuration. The audit actor records it
    /// with the fragment: <c>{model}/extraction.v3+travel.v1</c>.
    /// </summary>
    public string ExtractionPrompt { get; }

    /// <summary>
    /// The assistant prompt version (default <see cref="VerticalPackCompiler.DefaultAssistantPrompt"/>) for the site's
    /// consultant chat (T4d.5). A per-pack setting, like <see cref="ExtractionPrompt"/>.
    /// </summary>
    public string AssistantPrompt { get; }

    /// <summary>
    /// The assistant fragment's version name (e.g. <c>assistant.travel.v1</c>, the file
    /// <c>Ai/Prompts/verticals/assistant.travel.v1.md</c>): who the consultant is on this site. Optional; without one the
    /// assistant template gets the pack's <see cref="Description"/>.
    /// </summary>
    public string? AssistantFragment { get; }

    /// <summary>
    /// The Ask prompt version (default <see cref="VerticalPackCompiler.DefaultAskPrompt"/>) for answering a visitor's
    /// question from the catalog (T4d.11). A per-pack setting, like <see cref="AssistantPrompt"/>.
    /// </summary>
    public string AskPrompt { get; }

    /// <summary>
    /// The Ask fragment's version name (e.g. <c>ask.travel.v1</c>, the file <c>Ai/Prompts/verticals/ask.travel.v1.md</c>):
    /// what the site offers and how its answers sound. Optional; without one the Ask template gets the pack's
    /// <see cref="Description"/>.
    /// </summary>
    public string? AskFragment { get; }

    /// <summary>The allowed predicates and what each means.</summary>
    public PredicateVocabulary Predicates { get; }

    /// <summary>What the profile does with facts about people other than the guest (from <c>extraction.v3</c>, T3c.2).</summary>
    public AboutPolicy AboutOthers { get; }

    /// <summary>Built-in code the pack switches on.</summary>
    public PackFeatures Features { get; }

    /// <summary>
    /// Service-status phrases (order status, booking status, refunds): a text that contains one and no first-person
    /// statement is not worth extracting. Plain phrases, matched case-insensitively at word boundaries, never regexes.
    /// </summary>
    public IReadOnlyList<string> PreFilterPhrases { get; }

    /// <summary>The kinds of catalog item, with the attributes rules may name (item kinds in the catalog: T3c.4).</summary>
    public IReadOnlyList<ItemKind> ItemKinds { get; }

    /// <summary>Incoming event kinds mapped to a signal kind, e.g. <c>BOOKING</c> → <see cref="SignalKind.Order"/> (wired in T3c.6).</summary>
    public IReadOnlyDictionary<string, SignalKind> EventKindAliases { get; }

    /// <summary>Fact-conditional filters and boosts (applied from T3c.5).</summary>
    public IReadOnlyList<FactRule> FactRules { get; }

    /// <summary>Explanation texts by key (e.g. <c>reason.popular</c>); tenant configuration still overrides them.</summary>
    public IReadOnlyDictionary<string, string> Explanations { get; }

    /// <summary>The CDP trait map: which facts and aggregates become which keys (used by the CDP Sync Worker, T4.2).</summary>
    public IReadOnlyList<CdpTrait> CdpTraits { get; }

    /// <summary><c>{name}.v{version}</c>, for logs and telemetry.</summary>
    public override string ToString() => $"{Name}.v{Version}";
}

/// <summary>What the profile does with a fact about someone other than the guest (ADR-0015 §4).</summary>
public enum AboutPolicy
{
    /// <summary>Not stored at all.</summary>
    Drop,

    /// <summary>Stored, but never read as the guest's own taste (retail: a gift recipient).</summary>
    Context,

    /// <summary>Stored, and usable by fact rules (travel: a member of the travel party).</summary>
    Companion,
}

/// <summary>Who a fact is about (<c>memory_fact.about</c>, from <c>extraction.v3</c>).</summary>
public enum FactAbout
{
    Self,
    Companion,
    Other,
}

/// <summary>Built-in code a pack switches on.</summary>
/// <param name="Budget">Budget subjects (<c>budget</c>, <c>max_price</c>, ...) become the profile's budget filter.</param>
/// <param name="Sizes">Size subjects (<c>size</c>, <c>*_size</c>) become the profile's size filter.</param>
public sealed record PackFeatures(bool Budget, bool Sizes);

/// <summary>A kind of catalog item (<c>product</c>; <c>destination</c>, <c>hotel</c>).</summary>
/// <param name="Name">The kind, as in <c>product.kind</c>.</param>
/// <param name="Attributes">The item attributes this kind has, which fact rules may name.</param>
public sealed record ItemKind(string Name, IReadOnlyList<string> Attributes);

/// <summary>
/// "When the guest has a fact matching <see cref="Match"/> (and facts matching every <see cref="Also"/> condition),
/// apply <see cref="Effects"/> to the items, and explain it with <see cref="ExplanationKey"/>" (architecture §5.1).
/// </summary>
public sealed record FactRule(string Id, FactRuleMatch Match, IReadOnlyList<FactRuleEffect> Effects, string? ExplanationKey, string? Label)
{
    /// <summary>Further conditions: for each, the guest has some fact that matches it (anniversary <b>and</b> couple).</summary>
    public IReadOnlyList<FactRuleMatch> Also { get; init; } = [];
}

/// <summary>Which facts fire a rule. Every set part must match.</summary>
/// <param name="Subject">The fact subject.</param>
/// <param name="Predicate">The predicate, or null for any.</param>
/// <param name="Semantics">The predicate's meaning, or null for any.</param>
/// <param name="Values">
/// The fact value contains one of these as a whole phrase, ignoring case (<c>family</c> matches "family 2+2"); empty
/// for any value.
/// </param>
/// <param name="About">Who the fact is about, or null for anyone.</param>
/// <param name="AtMost">The first number in the fact value is at most this (in <paramref name="Unit"/>).</param>
/// <param name="AtLeast">The first number in the fact value is at least this (in <paramref name="Unit"/>).</param>
/// <param name="Unit">
/// <c>hours</c> to read a duration ("90 minutes" is 1.5, "2 days" is 48, a bare number is hours); null compares the
/// bare number.
/// </param>
public sealed record FactRuleMatch(
    string Subject,
    string? Predicate,
    PredicateSemantics? Semantics,
    IReadOnlyList<string> Values,
    FactAbout? About,
    double? AtMost = null,
    double? AtLeast = null,
    string? Unit = null);

/// <summary>The units a rule's numeric match understands.</summary>
public static class FactRuleUnits
{
    /// <summary>A duration in hours: minutes and days are converted, a bare number is hours.</summary>
    public const string Hours = "hours";
}

/// <summary>What a fired rule does.</summary>
public enum FactRuleEffectType
{
    /// <summary>Only items whose attribute matches stay.</summary>
    Require,

    /// <summary>Items whose attribute matches are removed.</summary>
    Exclude,

    /// <summary>Items whose attribute matches score higher by <see cref="FactRuleEffect.Weight"/>.</summary>
    Boost,

    /// <summary>The item whose name or id is the fact's value is removed ("visited Bali").</summary>
    ExcludeNamedItem,
}

/// <summary>How an effect compares the item attribute.</summary>
public enum AttributeComparison
{
    /// <summary>The attribute equals the value (ignoring case). Written <c>equals</c> in a pack.</summary>
    Equal,

    /// <summary>One of the attribute's values (a multi-valued attribute) equals the value.</summary>
    Contains,
}

/// <summary>One effect of a rule.</summary>
/// <param name="Type">What it does.</param>
/// <param name="Attribute">The item attribute it looks at; null for <see cref="FactRuleEffectType.ExcludeNamedItem"/>.</param>
/// <param name="Value">The value to compare with, or null to use the fact's own value.</param>
/// <param name="Comparison">How the attribute is compared.</param>
/// <param name="Weight">For <see cref="FactRuleEffectType.Boost"/>: how much the score rises.</param>
/// <param name="Kinds">The item kinds it applies to; empty for every kind.</param>
public sealed record FactRuleEffect(
    FactRuleEffectType Type,
    string? Attribute,
    string? Value,
    AttributeComparison Comparison,
    double Weight,
    IReadOnlyList<string> Kinds);

/// <summary>Where a CDP trait's value comes from.</summary>
public enum CdpTraitSource
{
    /// <summary>The active facts with a subject.</summary>
    Fact,

    /// <summary>A behaviour aggregate dimension (<c>brand</c>, <c>category</c>, <c>price_band</c>).</summary>
    Aggregate,

    /// <summary>A field of the guest profile (<c>budget</c>, ...).</summary>
    Profile,
}

/// <summary>How many values a CDP trait keeps.</summary>
public enum CdpTraitReduction
{
    /// <summary>The most recent value.</summary>
    Latest,

    /// <summary>The <see cref="CdpTrait.Top"/> strongest values, as a list.</summary>
    Top,
}

/// <summary>The value type of a CDP trait.</summary>
public enum CdpTraitValueType
{
    String,
    Number,
    Boolean,
    Date,
    List,
}

/// <summary>One CDP trait (architecture §6.2). <see cref="Key"/> is composed with the <c>Cdp:Traits:Prefix</c> (default <c>memory</c>) into a camelCase CDP key, <c>memoryTravelParty</c> (<c>CdpKeys.Compose</c>, ADR-0017).</summary>
/// <param name="Key">The key without prefix, e.g. <c>travelParty</c>.</param>
/// <param name="Source">Where the value comes from.</param>
/// <param name="SourceName">The fact subject, aggregate dimension or profile field.</param>
/// <param name="Reduction">How many values are kept.</param>
/// <param name="Top">For <see cref="CdpTraitReduction.Top"/>: how many.</param>
/// <param name="Type">The value type sent to CDP.</param>
/// <param name="Values">
/// For fact traits, or null: the values the trait may carry. A fact's value becomes the first of them it contains as a
/// whole word, ignoring case (<see cref="PhraseMatcher"/>), so a marketer's condition can compare exact values.
/// </param>
public sealed record CdpTrait(
    string Key,
    CdpTraitSource Source,
    string SourceName,
    CdpTraitReduction Reduction,
    int Top,
    CdpTraitValueType Type,
    IReadOnlyList<string>? Values = null);

/// <summary>The vertical pack a tenant uses.</summary>
public interface IVerticalPackProvider
{
    /// <summary>
    /// The tenant's pack (<c>Vertical:Tenants:{tenantId}:Pack</c>, else <c>Vertical:Pack</c>), with the configuration
    /// overrides applied. Packs are validated at startup, so this does not fail for a configured tenant.
    /// </summary>
    VerticalPack Get(Guid tenantId);
}
