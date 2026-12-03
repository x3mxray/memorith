using System.Collections.Concurrent;

namespace Memorith.Infrastructure.Ai;

/// <summary>
/// The versioned prompt files in <c>Ai/Prompts/</c> (embedded in this assembly). A prompt is named by its version,
/// the file name without <c>.md</c> (e.g. <c>extraction.v1</c>); that version is what <c>fact_audit.actor</c>
/// records. A changed prompt is a new file with a new version, never an edit of a released one.
/// </summary>
public static class PromptLibrary
{
    /// <summary>
    /// The generic fact extraction template (T3c.2) with the vertical pack's fragment inserted at
    /// <see cref="FragmentPlaceholder"/>. Which version a tenant uses is a pack setting
    /// (<c>VerticalPack.ExtractionPrompt</c>), not this constant.
    /// </summary>
    public const string ExtractionV3 = "extraction.v3";

    /// <summary>The retail-only extraction prompt of T2.6, kept so the evaluation can compare versions.</summary>
    public const string ExtractionV2 = "extraction.v2";

    /// <summary>The first extraction prompt (T2.4), kept so the evaluation can compare versions.</summary>
    public const string ExtractionV1 = "extraction.v1";

    /// <summary>Where a template takes the vertical pack's fragment (<c>Ai/Prompts/verticals/{pack}.v{n}.md</c>).</summary>
    public const string FragmentPlaceholder = "{{vertical}}";

    /// <summary>The ambiguous write-cycle decision prompt (Consolidation role).</summary>
    public const string Consolidation = "consolidation.v1";

    private static readonly ConcurrentDictionary<string, string> Cache = new(StringComparer.Ordinal);

    private static readonly ConcurrentDictionary<(string Version, string Fragment), string> Composed = new();

    /// <summary>Whether prompt <paramref name="version"/> is embedded (used to validate a vertical pack's prompt fragment).</summary>
    public static bool Exists(string version) =>
        !string.IsNullOrWhiteSpace(version)
        && (Cache.ContainsKey(version) || typeof(PromptLibrary).Assembly.GetManifestResourceInfo($"Memorith.Prompts.{version}.md") is not null);

    /// <summary>Whether prompt fragment <paramref name="name"/> (e.g. <c>travel.v1</c>) is embedded from <c>Ai/Prompts/verticals/</c>.</summary>
    public static bool FragmentExists(string name) => !string.IsNullOrWhiteSpace(name) && Exists(FragmentVersion(name));

    /// <summary>The text of prompt fragment <paramref name="name"/> (e.g. <c>travel.v1</c>).</summary>
    /// <exception cref="InvalidOperationException">No such fragment is embedded.</exception>
    public static string GetFragment(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return Get(FragmentVersion(name));
    }

    /// <summary>Whether template <paramref name="version"/> takes a vertical pack fragment (<c>extraction.v3</c> and later).</summary>
    public static bool TakesFragment(string version) => Get(version).Contains(FragmentPlaceholder, StringComparison.Ordinal);

    /// <summary>
    /// The system prompt: template <paramref name="version"/> with <paramref name="fragment"/> inserted when the
    /// template takes one. Byte-identical for the same pair, so the provider's prompt cache keeps working.
    /// </summary>
    /// <exception cref="InvalidOperationException">The template takes a fragment and none is given, or one is missing.</exception>
    public static string Compose(string version, string? fragment)
    {
        var template = Get(version);
        if (!template.Contains(FragmentPlaceholder, StringComparison.Ordinal))
        {
            return template;
        }

        if (string.IsNullOrWhiteSpace(fragment))
        {
            throw new InvalidOperationException($"Prompt '{version}' needs a vertical pack prompt fragment, and the pack has none.");
        }

        return Composed.GetOrAdd(
            (version, fragment.Trim()),
            static (key, t) => t.Replace(FragmentPlaceholder, GetFragment(key.Fragment), StringComparison.Ordinal),
            template);
    }

    /// <summary>
    /// The prompt name recorded in the audit actor: <c>extraction.v3+travel.v1</c> when the template takes a
    /// fragment, otherwise the template's own version (<c>extraction.v2</c>).
    /// </summary>
    public static string Describe(string version, string? fragment) =>
        TakesFragment(version) && !string.IsNullOrWhiteSpace(fragment) ? $"{version}+{fragment}" : version;

    /// <summary>The text of prompt <paramref name="version"/>.</summary>
    /// <exception cref="InvalidOperationException">No such prompt is embedded.</exception>
    public static string Get(string version)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        return Cache.GetOrAdd(version, static v =>
        {
            var name = $"Memorith.Prompts.{v}.md";
            using var stream = typeof(PromptLibrary).Assembly.GetManifestResourceStream(name)
                ?? throw new InvalidOperationException($"Prompt '{v}' is not embedded (expected resource {name}).");
            using var reader = new StreamReader(stream);

            // Normalized line endings, so the prefix is byte-identical on every platform (provider prompt caching).
            return reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        });
    }

    private static string FragmentVersion(string name) => $"verticals.{name.Trim()}";
}
