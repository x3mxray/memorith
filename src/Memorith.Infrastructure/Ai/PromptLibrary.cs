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
    /// The fact extraction prompt (Extraction role). v2 since T2.6 (golden-set evaluation,
    /// docs/evaluation/extraction-2026-11-06.md); <see cref="ExtractionV1"/> is kept for comparison.
    /// </summary>
    public const string Extraction = "extraction.v2";

    /// <summary>The first extraction prompt (T2.4), kept so the evaluation can compare versions.</summary>
    public const string ExtractionV1 = "extraction.v1";

    /// <summary>The ambiguous write-cycle decision prompt (Consolidation role).</summary>
    public const string Consolidation = "consolidation.v1";

    private static readonly ConcurrentDictionary<string, string> Cache = new(StringComparer.Ordinal);

    /// <summary>Whether prompt <paramref name="version"/> is embedded (used to validate a vertical pack's prompt fragment).</summary>
    public static bool Exists(string version) =>
        !string.IsNullOrWhiteSpace(version)
        && (Cache.ContainsKey(version) || typeof(PromptLibrary).Assembly.GetManifestResourceInfo($"Memorith.Prompts.{version}.md") is not null);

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
}
