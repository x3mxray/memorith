using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Memorith.Core.Guests;

namespace Memorith.Core.Intake;

/// <summary>
/// Keeps plain email addresses out of stored event payloads (architecture §13: emails are stored only as
/// SHA-256 hashes). Applied to every event body before it is stored.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>A string property whose name contains <c>email</c> (any case) is replaced by <c>{name}Sha256</c>
/// holding <see cref="EmailHash.Compute"/> of the value, so identity resolution can still match it. A value
/// that already is a hash, or a property already named <c>...Sha256</c>, is kept.</item>
/// <item>Any other string (free text such as chat or a review) has embedded addresses replaced by
/// <see cref="Redacted"/>.</item>
/// </list>
/// </remarks>
public static partial class EmailScrubber
{
    public const string Redacted = "[email]";

    private const string HashSuffix = "Sha256";

    /// <summary>Scrubs <paramref name="node"/> in place (objects and arrays, recursively).</summary>
    public static void Scrub(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                ScrubObject(obj);
                break;
            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    if (array[i] is JsonValue value && value.TryGetValue<string>(out var text))
                    {
                        array[i] = RedactText(text);
                    }
                    else
                    {
                        Scrub(array[i]);
                    }
                }

                break;
        }
    }

    /// <summary>Replaces every email address inside <paramref name="text"/> with <see cref="Redacted"/>.</summary>
    public static string RedactText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!text.Contains('@', StringComparison.Ordinal))
        {
            return text;
        }

        try
        {
            return EmailPattern().Replace(text, Redacted);
        }
        catch (RegexMatchTimeoutException)
        {
            // Never store text that could not be checked.
            return Redacted;
        }
    }

    private static void ScrubObject(JsonObject obj)
    {
        List<(string Name, string Value)>? emailProperties = null;
        List<(string Name, string Value)>? redactions = null;

        foreach (var (name, child) in obj)
        {
            if (child is JsonValue value && value.TryGetValue<string>(out var text))
            {
                if (IsEmailPropertyName(name) && !EmailHash.IsHash(text))
                {
                    (emailProperties ??= []).Add((name, text));
                }
                else if (!EmailHash.IsHash(text))
                {
                    var redacted = RedactText(text);
                    if (!string.Equals(redacted, text, StringComparison.Ordinal))
                    {
                        (redactions ??= []).Add((name, redacted));
                    }
                }
            }
            else
            {
                Scrub(child);
            }
        }

        foreach (var (name, redacted) in redactions ?? [])
        {
            obj[name] = redacted;
        }

        foreach (var (name, email) in emailProperties ?? [])
        {
            obj.Remove(name);
            if (!string.IsNullOrWhiteSpace(email))
            {
                obj[name + HashSuffix] = EmailHash.Compute(email);
            }
        }
    }

    private static bool IsEmailPropertyName(string name) =>
        name.Contains("email", StringComparison.OrdinalIgnoreCase)
        && !name.EndsWith(HashSuffix, StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9\-]+(\.[A-Za-z0-9\-]+)*\.[A-Za-z]{2,}", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex EmailPattern();
}
