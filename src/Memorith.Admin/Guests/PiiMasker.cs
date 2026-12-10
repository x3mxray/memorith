using System.Text.RegularExpressions;
using Memorith.Core.Intake;

namespace Memorith.Admin.Guests;

/// <summary>
/// Masks personal data on guest pages according to the staff member's role (architecture §10.3): a Viewer (anyone
/// without <c>CanEdit</c>) sees identifiers and free text masked; an Editor sees them as stored.
/// </summary>
/// <remarks>
/// What is masked: identifier values (browser ids, CDP guest refs, site login ids and their hashes) keep only a short
/// head and tail; free text (signal text, fact text and values) has email addresses and phone-like digit runs replaced.
/// Fact structure (type, subject, predicate) and the internal guest id are not personal data and are never masked.
/// </remarks>
public sealed partial class PiiMasker
{
    public const string MaskedIdentifier = "••••";
    public const string MaskedPhone = "[phone]";

    private const int VisibleHead = 4;
    private const int VisibleTail = 2;
    private const int MinLengthToShowEnds = 12;

    private PiiMasker(bool masking) => IsMasking = masking;

    /// <summary>Shows everything as stored (Editor).</summary>
    public static PiiMasker None { get; } = new(masking: false);

    /// <summary>Masks identifiers and free text (Viewer, and any staff role without <c>CanEdit</c>).</summary>
    public static PiiMasker Masking { get; } = new(masking: true);

    public bool IsMasking { get; }

    /// <summary>The mask for a staff member: unmasked only with <c>CanEdit</c>.</summary>
    public static PiiMasker For(bool canEdit) => canEdit ? None : Masking;

    /// <summary>
    /// An identifier value: unchanged when not masking; otherwise its first 4 and last 2 characters around an ellipsis
    /// (<c>1d4e…a7</c>), or <see cref="MaskedIdentifier"/> when it is shorter than 12 characters.
    /// </summary>
    public string Identifier(string? value)
    {
        if (string.IsNullOrEmpty(value) || !IsMasking)
        {
            return value ?? string.Empty;
        }

        return value.Length < MinLengthToShowEnds
            ? MaskedIdentifier
            : string.Concat(value.AsSpan(0, VisibleHead), "…", value.AsSpan(value.Length - VisibleTail));
    }

    /// <summary>Free text: unchanged when not masking; otherwise email addresses and phone-like numbers replaced.</summary>
    public string Text(string? value)
    {
        if (string.IsNullOrEmpty(value) || !IsMasking)
        {
            return value ?? string.Empty;
        }

        return PhonePattern().Replace(EmailScrubber.RedactText(value), MaskedPhone);
    }

    // Nine or more digits, optionally separated by spaces, dots, dashes or brackets, with an optional leading '+':
    // phone numbers, and also card or account numbers, none of which a Viewer needs. Nine, so dates (2026-12-10) and
    // prices stay readable.
    [GeneratedRegex(@"\+?\d(?:[ .\-()]{0,2}\d){8,}", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex PhonePattern();
}
