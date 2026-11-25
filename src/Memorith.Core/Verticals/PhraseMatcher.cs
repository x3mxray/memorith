using System.Globalization;

namespace Memorith.Core.Verticals;

/// <summary>
/// Finds plain phrases from a pack or configuration in visitor text: case-insensitive, at word boundaries (a phrase
/// edge that is a letter or digit must not continue into another letter or digit, as <c>\b</c> would require).
/// Never a regex built from configuration, so the cost stays linear in the text for each phrase and no pack can
/// introduce a pathological pattern.
/// </summary>
public static class PhraseMatcher
{
    /// <summary>True when <paramref name="text"/> contains any of <paramref name="phrases"/>.</summary>
    public static bool ContainsAny(string? text, IReadOnlyList<string> phrases)
    {
        ArgumentNullException.ThrowIfNull(phrases);
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        foreach (var phrase in phrases)
        {
            if (Contains(text, phrase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>True when <paramref name="text"/> contains <paramref name="phrase"/> at word boundaries.</summary>
    public static bool Contains(string text, string phrase)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (string.IsNullOrEmpty(phrase))
        {
            return false;
        }

        var from = 0;
        while (from <= text.Length - phrase.Length)
        {
            var at = text.IndexOf(phrase, from, StringComparison.OrdinalIgnoreCase);
            if (at < 0)
            {
                return false;
            }

            var end = at + phrase.Length;
            if (Boundary(text, at) && Boundary(text, end))
            {
                return true;
            }

            from = at + 1;
        }

        return false;
    }

    /// <summary>A word boundary at <paramref name="index"/>: exactly one side is a word character.</summary>
    private static bool Boundary(string text, int index)
    {
        var before = index > 0 && IsWord(text[index - 1]);
        var after = index < text.Length && IsWord(text[index]);
        return before != after;
    }

    /// <summary>The characters <c>\w</c> matches: letters, decimal digits, non-spacing marks and connector punctuation.</summary>
    private static bool IsWord(char c) =>
        char.IsLetterOrDigit(c) || CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.ConnectorPunctuation;
}
