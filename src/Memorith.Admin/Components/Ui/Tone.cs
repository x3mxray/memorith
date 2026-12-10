using System.Collections.Frozen;

namespace Memorith.Admin.Components.Ui;

/// <summary>
/// The colour tone of a status word shown as a <see cref="Badge"/>: fact and guest statuses, audit actions, CDP sync
/// states and consent. Unknown words are neutral, so a new status never breaks a page.
/// </summary>
public static class Tone
{
    public const string Positive = "positive";
    public const string Caution = "caution";
    public const string Critical = "critical";
    public const string Neutral = "neutral";

    private static readonly FrozenDictionary<string, string> Tones = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["active"] = Positive,
        ["synced"] = Positive,
        ["granted"] = Positive,
        ["add"] = Positive,
        ["on"] = Positive,
        ["candidate"] = Caution,
        ["validated"] = Caution,
        ["expired"] = Caution,
        ["erasing"] = Caution,
        ["update"] = Caution,
        ["expire"] = Caution,
        ["pending"] = Caution,
        ["unaddressable"] = Caution,
        ["erased"] = Critical,
        ["rejected"] = Critical,
        ["delete"] = Critical,
        ["erase"] = Critical,
        ["failed"] = Critical,
        ["denied"] = Critical,
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>The tone of <paramref name="status"/>: positive, caution, critical or neutral.</summary>
    public static string Of(string? status) =>
        status is not null && Tones.TryGetValue(status.Trim(), out var tone) ? tone : Neutral;
}
