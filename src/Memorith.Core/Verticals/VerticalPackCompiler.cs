using System.Globalization;
using Memorith.Core.Signals;

namespace Memorith.Core.Verticals;

/// <summary>A vertical pack is invalid; <see cref="Errors"/> lists every problem found.</summary>
public sealed class VerticalPackException : Exception
{
    public VerticalPackException()
        : this("The vertical pack is invalid.", [])
    {
    }

    public VerticalPackException(string message)
        : base(message)
    {
        Errors = [message];
    }

    public VerticalPackException(string message, Exception innerException)
        : base(message, innerException)
    {
        Errors = [message];
    }

    public VerticalPackException(string message, IReadOnlyList<string> errors)
        : base(errors.Count == 0 ? message : message + Environment.NewLine + string.Join(Environment.NewLine, errors.Select(e => "  - " + e)))
    {
        Errors = errors;
    }

    public IReadOnlyList<string> Errors { get; } = [];
}

/// <summary>
/// Validates a <see cref="VerticalPackDefinition"/> and builds the <see cref="VerticalPack"/>. Every problem is
/// collected, so one start reports all of them: unknown predicate semantics, duplicate item kinds, fact rules that
/// name an unknown predicate, item kind or attribute, alias targets that are not signal kinds, and malformed traits.
/// A misconfigured rule would otherwise silently do nothing (ADR-0015, consequences).
/// </summary>
public static class VerticalPackCompiler
{
    /// <summary>
    /// Item fields every catalog item has (the promoted <c>product</c> columns and the engine's derived fields), so a
    /// rule may name them without an item kind declaring them.
    /// </summary>
    public static IReadOnlyList<string> BuiltInAttributes { get; } =
        ["sku", "name", "brand", "category", "categories", "price", "salePrice", "currency", "inStock", "priceBand"];

    /// <summary>The extraction prompt of a pack that names none.</summary>
    public const string DefaultExtractionPrompt = "extraction.v3";

    /// <summary>The assistant prompt of a pack that names none.</summary>
    public const string DefaultAssistantPrompt = "assistant.v1";

    /// <summary>The Ask prompt of a pack that names none.</summary>
    public const string DefaultAskPrompt = "ask.v1";

    /// <summary>Builds the pack, or throws <see cref="VerticalPackException"/> listing every problem.</summary>
    /// <param name="definition">The pack as bound from <c>pack.json</c> plus overrides.</param>
    /// <param name="expectedName">The name the pack was loaded by; the pack's own <c>name</c> must equal it.</param>
    /// <param name="fragmentExists">Whether a prompt fragment is embedded, to check <c>promptFragment</c>; null skips the check.</param>
    /// <param name="promptExists">Whether a prompt version is embedded, to check <c>extractionPrompt</c>; null skips the check.</param>
    public static VerticalPack Compile(
        VerticalPackDefinition definition,
        string? expectedName = null,
        Func<string, bool>? fragmentExists = null,
        Func<string, bool>? promptExists = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var errors = new List<string>();
        var name = definition.Name?.Trim() ?? string.Empty;
        if (!IsIdentifier(name, allowHyphen: true))
        {
            errors.Add($"name '{name}' must be lower case letters, digits, '_' or '-', starting with a letter.");
        }
        else if (expectedName is not null && !string.Equals(name, expectedName, StringComparison.Ordinal))
        {
            errors.Add($"name '{name}' does not match the pack it was loaded as ('{expectedName}').");
        }

        if (definition.Version < 1)
        {
            errors.Add("version must be 1 or higher.");
        }

        var fragment = Blank(definition.PromptFragment);
        if (fragment is not null && fragmentExists is not null && !fragmentExists(fragment))
        {
            errors.Add($"promptFragment '{fragment}' is not an embedded prompt fragment.");
        }

        var extractionPrompt = Blank(definition.ExtractionPrompt) ?? DefaultExtractionPrompt;
        if (promptExists is not null && !promptExists(extractionPrompt))
        {
            errors.Add($"extractionPrompt '{extractionPrompt}' is not an embedded prompt.");
        }

        var assistantPrompt = Blank(definition.AssistantPrompt) ?? DefaultAssistantPrompt;
        if (promptExists is not null && !promptExists(assistantPrompt))
        {
            errors.Add($"assistantPrompt '{assistantPrompt}' is not an embedded prompt.");
        }

        var assistantFragment = Blank(definition.AssistantFragment);
        if (assistantFragment is not null && fragmentExists is not null && !fragmentExists(assistantFragment))
        {
            errors.Add($"assistantFragment '{assistantFragment}' is not an embedded prompt fragment.");
        }

        var askPrompt = Blank(definition.AskPrompt) ?? DefaultAskPrompt;
        if (promptExists is not null && !promptExists(askPrompt))
        {
            errors.Add($"askPrompt '{askPrompt}' is not an embedded prompt.");
        }

        var askFragment = Blank(definition.AskFragment);
        if (askFragment is not null && fragmentExists is not null && !fragmentExists(askFragment))
        {
            errors.Add($"askFragment '{askFragment}' is not an embedded prompt fragment.");
        }

        var predicates = Predicates(definition, errors);
        var about = About(definition.AboutOthers, errors);
        var phrases = Phrases(definition.PreFilterPhrases, errors);
        var kinds = Kinds(definition.ItemKinds, errors);
        var aliases = Aliases(definition.EventKindAliases, errors);
        var explanations = Explanations(definition.Explanations, errors);
        var rules = Rules(definition.FactRules, predicates, kinds, explanations, errors);
        var traits = Traits(definition.CdpTraits, errors);

        if (errors.Count > 0)
        {
            var label = name.Length == 0 ? expectedName ?? "(unnamed)" : name;
            throw new VerticalPackException($"Vertical pack '{label}' is invalid:", errors);
        }

        return new VerticalPack(
            name,
            definition.Version,
            Blank(definition.Description),
            fragment,
            extractionPrompt,
            assistantPrompt,
            assistantFragment,
            askPrompt,
            askFragment,
            predicates,
            about,
            new PackFeatures(definition.Features?.Budget ?? false, definition.Features?.Sizes ?? false),
            phrases,
            kinds,
            aliases,
            rules,
            explanations,
            traits);
    }

    private static PredicateVocabulary Predicates(VerticalPackDefinition definition, List<string> errors)
    {
        var list = new List<PredicateDefinition>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (rawName, options) in definition.Predicates ?? [])
        {
            var name = PredicateVocabulary.Normalize(rawName);
            if (!IsIdentifier(name, allowHyphen: false))
            {
                errors.Add($"predicate '{rawName}': the name must be snake_case.");
                continue;
            }

            if (!seen.Add(name))
            {
                errors.Add($"predicate '{name}' is listed twice.");
                continue;
            }

            if (ParseSemantics(options?.Semantics) is { } semantics)
            {
                list.Add(new PredicateDefinition(name, semantics, options!.Extract));
            }
            else
            {
                errors.Add($"predicate '{name}': unknown semantics '{options?.Semantics}'; expected {Expected<PredicateSemantics>()}.");
            }
        }

        if (list.Count == 0 && !errors.Any(e => e.StartsWith("predicate", StringComparison.Ordinal)))
        {
            errors.Add("predicates: at least one predicate is needed.");
        }

        return new PredicateVocabulary(list);
    }

    private static AboutPolicy About(string? value, List<string> errors)
    {
        if (TryParse<AboutPolicy>(value, out var policy))
        {
            return policy;
        }

        errors.Add($"aboutOthers: unknown policy '{value}'; expected {Expected<AboutPolicy>()}.");
        return AboutPolicy.Drop;
    }

    private static List<string> Phrases(List<string>? phrases, List<string> errors)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < (phrases?.Count ?? 0); i++)
        {
            var phrase = phrases![i]?.Trim();
            if (string.IsNullOrEmpty(phrase))
            {
                errors.Add($"preFilterPhrases[{i}] is empty.");
            }
            else if (phrase.Length > 200)
            {
                errors.Add($"preFilterPhrases[{i}] is longer than 200 characters.");
            }
            else if (seen.Add(phrase))
            {
                result.Add(phrase);
            }
        }

        return result;
    }

    private static List<ItemKind> Kinds(List<ItemKindOptions>? kinds, List<string> errors)
    {
        var result = new List<ItemKind>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < (kinds?.Count ?? 0); i++)
        {
            var kind = kinds![i];
            var name = kind?.Name?.Trim() ?? string.Empty;
            if (!IsIdentifier(name, allowHyphen: true))
            {
                errors.Add($"itemKinds[{i}]: name '{name}' must be lower case letters, digits, '_' or '-', starting with a letter.");
                continue;
            }

            if (!seen.Add(name))
            {
                errors.Add($"itemKinds: kind '{name}' is listed twice.");
                continue;
            }

            var attributes = new List<string>();
            foreach (var attribute in kind!.Attributes ?? [])
            {
                if (string.IsNullOrWhiteSpace(attribute))
                {
                    errors.Add($"itemKinds '{name}': an attribute name is empty.");
                }
                else if (!attributes.Contains(attribute.Trim(), StringComparer.OrdinalIgnoreCase))
                {
                    attributes.Add(attribute.Trim());
                }
            }

            result.Add(new ItemKind(name, attributes));
        }

        if (result.Count == 0 && !errors.Any(e => e.StartsWith("itemKinds", StringComparison.Ordinal)))
        {
            errors.Add("itemKinds: at least one item kind is needed.");
        }

        return result;
    }

    private static Dictionary<string, SignalKind> Aliases(Dictionary<string, string>? aliases, List<string> errors)
    {
        var result = new Dictionary<string, SignalKind>(StringComparer.OrdinalIgnoreCase);
        foreach (var (rawAlias, target) in aliases ?? [])
        {
            var alias = rawAlias.Trim();
            if (alias.Length == 0)
            {
                errors.Add("eventKindAliases: an alias is empty.");
                continue;
            }

            if (ParseSignalKind(alias) is not null)
            {
                errors.Add($"eventKindAliases '{alias}': a built-in event kind cannot be an alias.");
                continue;
            }

            if (ParseSignalKind(target) is { } kind)
            {
                result[alias] = kind;
            }
            else
            {
                errors.Add($"eventKindAliases '{alias}': unknown event kind '{target}'; expected one of " +
                    $"{string.Join(", ", Enum.GetValues<SignalKind>().Select(SignalKindName))}.");
            }
        }

        return result;
    }

    private static Dictionary<string, string> Explanations(Dictionary<string, string>? explanations, List<string> errors)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, text) in explanations ?? [])
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                errors.Add("explanations: a key is empty.");
            }
            else if (string.IsNullOrWhiteSpace(text))
            {
                errors.Add($"explanations '{key}': the text is empty.");
            }
            else
            {
                result[key.Trim()] = text.Trim();
            }
        }

        return result;
    }

    private static List<FactRule> Rules(
        Dictionary<string, FactRuleOptions>? rules,
        PredicateVocabulary predicates,
        List<ItemKind> kinds,
        Dictionary<string, string> explanations,
        List<string> errors)
    {
        var result = new List<FactRule>();
        foreach (var (rawId, rule) in (rules ?? []).OrderBy(r => r.Key, StringComparer.Ordinal))
        {
            var id = rawId.Trim();
            var where = $"factRules '{id}'";
            var before = errors.Count;
            if (!IsIdentifier(id, allowHyphen: true))
            {
                errors.Add($"{where}: the id must be lower case letters, digits, '_' or '-', starting with a letter.");
            }

            var match = Match(rule?.Match ?? new FactRuleMatchOptions(), where, "match", predicates, errors);
            var also = new List<FactRuleMatch>();
            for (var i = 0; i < (rule?.Also?.Count ?? 0); i++)
            {
                also.Add(Match(rule!.Also[i] ?? new FactRuleMatchOptions(), where, $"also[{i}]", predicates, errors));
            }

            var effects = Effects(rule?.Effects, where, kinds, errors);
            var explanationKey = Blank(rule?.ExplanationKey);
            if (explanationKey is not null && !explanations.ContainsKey(explanationKey))
            {
                errors.Add($"{where}: explanationKey '{explanationKey}' has no text in the pack's explanations.");
            }

            if (errors.Count == before)
            {
                result.Add(new FactRule(id, match, effects, explanationKey, Blank(rule?.Label)) { Also = also });
            }
        }

        return result;
    }

    private static FactRuleMatch Match(FactRuleMatchOptions match, string where, string part, PredicateVocabulary predicates, List<string> errors)
    {
        var subject = PredicateVocabulary.Normalize(match.Subject);
        if (subject.Length == 0)
        {
            errors.Add($"{where}: {part}.subject is required.");
        }

        var predicate = Blank(match.Predicate) is { } p ? PredicateVocabulary.Normalize(p) : null;
        if (predicate is not null && !predicates.Contains(predicate))
        {
            errors.Add($"{where}: {part}.predicate '{predicate}' is not a predicate of the pack.");
        }

        PredicateSemantics? semantics = null;
        if (Blank(match.Semantics) is { } s)
        {
            semantics = ParseSemantics(s);
            if (semantics is null)
            {
                errors.Add($"{where}: unknown {part}.semantics '{s}'; expected {Expected<PredicateSemantics>()}.");
            }
        }

        FactAbout? about = null;
        if (Blank(match.About) is { } a)
        {
            if (TryParse<FactAbout>(a, out var parsed))
            {
                about = parsed;
            }
            else
            {
                errors.Add($"{where}: unknown {part}.about '{a}'; expected {Expected<FactAbout>()}.");
            }
        }

        if (match.AtMost is { } most && !double.IsFinite(most) || match.AtLeast is { } least && !double.IsFinite(least))
        {
            errors.Add($"{where}: {part}.atMost and {part}.atLeast must be finite numbers.");
        }

        var unit = Blank(match.Unit)?.ToLowerInvariant();
        if (unit is not null && unit != FactRuleUnits.Hours)
        {
            errors.Add($"{where}: unknown {part}.unit '{match.Unit}'; expected {FactRuleUnits.Hours} or none.");
        }

        var values = (match.Values ?? []).Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()).ToList();
        return new FactRuleMatch(subject, predicate, semantics, values, about, match.AtMost, match.AtLeast, unit);
    }

    private static List<FactRuleEffect> Effects(List<FactRuleEffectOptions>? effects, string where, List<ItemKind> kinds, List<string> errors)
    {
        var result = new List<FactRuleEffect>();
        if (effects is null || effects.Count == 0)
        {
            errors.Add($"{where}: at least one effect is needed.");
            return result;
        }

        for (var i = 0; i < effects.Count; i++)
        {
            var effect = effects[i] ?? new FactRuleEffectOptions();
            var at = $"{where} effects[{i}]";
            if (!TryParse<FactRuleEffectType>(effect.Type, out var type))
            {
                errors.Add($"{at}: unknown type '{effect.Type}'; expected {Expected<FactRuleEffectType>()}.");
                continue;
            }

            var comparison = AttributeComparison.Equal;
            if (Blank(effect.Comparison) is { } c)
            {
                if (c.Equals("equals", StringComparison.OrdinalIgnoreCase) || c.Equals("equal", StringComparison.OrdinalIgnoreCase))
                {
                    comparison = AttributeComparison.Equal;
                }
                else if (c.Equals("contains", StringComparison.OrdinalIgnoreCase))
                {
                    comparison = AttributeComparison.Contains;
                }
                else
                {
                    errors.Add($"{at}: unknown comparison '{c}'; expected equals, contains.");
                }
            }

            var targets = new List<ItemKind>();
            foreach (var kindName in effect.Kinds ?? [])
            {
                if (kinds.FirstOrDefault(k => string.Equals(k.Name, kindName?.Trim(), StringComparison.OrdinalIgnoreCase)) is { } kind)
                {
                    targets.Add(kind);
                }
                else
                {
                    errors.Add($"{at}: item kind '{kindName}' is not declared in itemKinds ({string.Join(", ", kinds.Select(k => k.Name))}).");
                }
            }

            var attribute = Blank(effect.Attribute);
            if (type == FactRuleEffectType.ExcludeNamedItem)
            {
                attribute = null;
            }
            else if (attribute is null)
            {
                errors.Add($"{at}: attribute is required for {Name(type)}.");
            }
            else
            {
                var scope = targets.Count > 0 ? targets : kinds;
                var known = BuiltInAttributes.Concat(scope.SelectMany(k => k.Attributes));
                if (!known.Contains(attribute, StringComparer.OrdinalIgnoreCase))
                {
                    errors.Add($"{at}: attribute '{attribute}' is not declared by item kind(s) {string.Join(", ", scope.Select(k => k.Name))} " +
                        "and is not a built-in item field.");
                }
            }

            if (type == FactRuleEffectType.Boost && !(effect.Weight > 0 && double.IsFinite(effect.Weight)))
            {
                errors.Add($"{at}: a boost needs a positive weight.");
            }

            result.Add(new FactRuleEffect(type, attribute, Blank(effect.Value), comparison, effect.Weight, [.. targets.Select(k => k.Name)]));
        }

        return result;
    }

    private static List<CdpTrait> Traits(Dictionary<string, CdpTraitOptions>? traits, List<string> errors)
    {
        var result = new List<CdpTrait>();
        foreach (var (rawKey, trait) in (traits ?? []).OrderBy(t => t.Key, StringComparer.Ordinal))
        {
            var key = rawKey.Trim();
            var where = $"cdpTraits '{key}'";
            var before = errors.Count;
            if (key.Length == 0 || !char.IsAsciiLetter(key[0]) || !key.All(char.IsAsciiLetterOrDigit))
            {
                errors.Add($"{where}: the key must be letters and digits, starting with a letter (it becomes a camelCase CDP key, ADR-0017).");
            }

            var from = Blank(trait?.From) ?? string.Empty;
            var colon = from.IndexOf(':', StringComparison.Ordinal);
            var source = CdpTraitSource.Fact;
            var sourceName = colon > 0 ? from[(colon + 1)..].Trim() : string.Empty;
            if (colon <= 0 || !TryParse(from[..colon], out source) || sourceName.Length == 0)
            {
                errors.Add($"{where}: from '{from}' must be fact:{{subject}}, aggregate:{{dimension}} or profile:{{field}}.");
            }
            else if (source == CdpTraitSource.Aggregate && !Cdp.CdpTraitProjector.TryParseDimension(sourceName, out _))
            {
                errors.Add($"{where}: unknown aggregate dimension '{sourceName}'; expected brand, category, price_band or product.");
            }
            else if (source == CdpTraitSource.Profile && !Cdp.CdpTraitProjector.ProfileFields.Contains(sourceName, StringComparer.OrdinalIgnoreCase))
            {
                errors.Add($"{where}: unknown profile field '{sourceName}'; expected {string.Join(", ", Cdp.CdpTraitProjector.ProfileFields)}.");
            }

            var reduction = CdpTraitReduction.Latest;
            if (Blank(trait?.Reduce) is { } r && !TryParse(r, out reduction))
            {
                errors.Add($"{where}: unknown reduce '{r}'; expected {Expected<CdpTraitReduction>()}.");
            }

            var top = trait?.Top ?? 3;
            if (reduction == CdpTraitReduction.Top && top < 1)
            {
                errors.Add($"{where}: top must be 1 or more.");
            }

            var type = CdpTraitValueType.String;
            if (Blank(trait?.Type) is { } t && !TryParse(t, out type))
            {
                errors.Add($"{where}: unknown type '{t}'; expected {Expected<CdpTraitValueType>()}.");
            }

            List<string>? values = null;
            if (trait?.Values is { } rawValues)
            {
                values = [.. rawValues.Select(v => (v ?? string.Empty).Trim())];
                if (source != CdpTraitSource.Fact)
                {
                    errors.Add($"{where}: values apply only to fact:{{subject}} traits.");
                }
                else if (type is not (CdpTraitValueType.String or CdpTraitValueType.List))
                {
                    errors.Add($"{where}: values need type string or list.");
                }
                else if (values.Count == 0 || values.Any(v => v.Length == 0))
                {
                    errors.Add($"{where}: values must be a non-empty list of non-blank phrases.");
                }
            }

            if (errors.Count == before)
            {
                result.Add(new CdpTrait(key, source, sourceName, reduction, top, type, values));
            }
        }

        return result;
    }

    /// <summary>The signal kind for an event kind name (<c>ORDER</c>, <c>support_note</c>, <c>SupportNote</c>), or null.</summary>
    public static SignalKind? ParseSignalKind(string? value)
    {
        var squashed = Squash(value);
        return Enum.GetValues<SignalKind>().Cast<SignalKind?>().FirstOrDefault(k => Squash(k.ToString()) == squashed && squashed.Length > 0);
    }

    private static PredicateSemantics? ParseSemantics(string? value) => TryParse<PredicateSemantics>(value, out var parsed) ? parsed : null;

    /// <summary>Parses an enum name ignoring case, '_' and '-' (<c>excludeNamedItem</c>, <c>exclude_named_item</c>).</summary>
    private static bool TryParse<T>(string? value, out T result)
        where T : struct, Enum
    {
        var squashed = Squash(value);
        foreach (var candidate in Enum.GetValues<T>())
        {
            if (squashed.Length > 0 && Squash(candidate.ToString()) == squashed)
            {
                result = candidate;
                return true;
            }
        }

        result = default;
        return false;
    }

    private static string Expected<T>()
        where T : struct, Enum => string.Join(", ", Enum.GetValues<T>().Select(v => Name(v)));

    /// <summary>The pack spelling of an enum value: camelCase (<c>excludeNamedItem</c>).</summary>
    private static string Name<T>(T value)
        where T : struct, Enum
    {
        var text = value.ToString();
        return char.ToLowerInvariant(text[0]).ToString(CultureInfo.InvariantCulture) + text[1..];
    }

    private static string SignalKindName(SignalKind kind) => kind switch
    {
        SignalKind.SupportNote => "SUPPORT_NOTE",
        _ => kind.ToString().ToUpperInvariant(),
    };

    private static string Squash(string? value) =>
        value is null ? string.Empty : value.Trim().Replace("_", string.Empty, StringComparison.Ordinal).Replace("-", string.Empty, StringComparison.Ordinal).ToUpperInvariant();

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool IsIdentifier(string value, bool allowHyphen) =>
        value.Length > 0 && char.IsAsciiLetterLower(value[0])
        && value.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '_' || (allowHyphen && c == '-'));
}
