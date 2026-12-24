using System.Globalization;
using Memorith.Core.Cdp;
using Memorith.Core.Verticals;

namespace Memorith.Core.Insights;

/// <summary>A guest belongs to the segment <see cref="Trait"/> = <see cref="Value"/> (one row of <c>trait_membership</c>).</summary>
/// <param name="Trait">The pack's trait key without prefix, e.g. <c>travelParty</c>.</param>
/// <param name="Value">The trait value, trimmed and lower-case, e.g. <c>friends</c>.</param>
public sealed record TraitMembership(string Trait, string Value);

/// <summary>
/// Turns a guest's projected traits (<see cref="CdpTraitProjector"/>, the same projection the CDP Sync Worker sends,
/// T4.2) into the segments the Insights API counts (architecture §9, T4d.9).
/// </summary>
/// <remarks>
/// A segment is one value of one trait. Date traits (<c>lastMemoryUpdate</c>) are not segments: every guest would
/// have a value of their own. A list trait (<c>top</c> reduction or <c>list</c> type) makes the guest a member of one
/// segment per listed value. Values are compared without case, so they are stored trimmed and lower-case, and cut to
/// <see cref="MaxValueLength"/>.
/// </remarks>
public static class TraitSegments
{
    /// <summary>Longest stored segment value; longer ones are cut.</summary>
    public const int MaxValueLength = 100;

    /// <summary>Longest trait key.</summary>
    public const int MaxTraitLength = 64;

    /// <summary>Whether <paramref name="trait"/> makes segments (every type but <see cref="CdpTraitValueType.Date"/>).</summary>
    public static bool IsSegment(CdpTrait trait)
    {
        ArgumentNullException.ThrowIfNull(trait);
        return trait.Type != CdpTraitValueType.Date && trait.Key.Length <= MaxTraitLength;
    }

    /// <summary>The pack's traits that make segments, in pack order.</summary>
    public static IReadOnlyList<CdpTrait> Of(VerticalPack pack)
    {
        ArgumentNullException.ThrowIfNull(pack);
        return [.. pack.CdpTraits.Where(IsSegment)];
    }

    /// <summary>
    /// The segments of a snapshot projected with an empty prefix (keys are the pack's trait keys), distinct and ordered
    /// by trait, then value.
    /// </summary>
    public static IReadOnlyList<TraitMembership> From(CdpTraitSnapshot snapshot, IEnumerable<CdpTrait> traits)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(traits);
        var result = new SortedSet<(string Trait, string Value)>();
        foreach (var trait in traits.Where(IsSegment))
        {
            if (!snapshot.Values.TryGetValue(trait.Key, out var raw))
            {
                continue;
            }

            var text = raw switch
            {
                string s => s,
                bool b => b ? "true" : "false",
                double d => d.ToString(CultureInfo.InvariantCulture),
                var other => Convert.ToString(other, CultureInfo.InvariantCulture) ?? string.Empty,
            };
            var parts = trait.Reduction == CdpTraitReduction.Top || trait.Type == CdpTraitValueType.List
                ? text.Split(CdpTraitProjector.ListSeparator)
                : [text];
            foreach (var part in parts)
            {
                if (Normalize(part) is { } value)
                {
                    result.Add((trait.Key, value));
                }
            }
        }

        return [.. result.Select(r => new TraitMembership(r.Trait, r.Value))];
    }

    /// <summary>A value as stored and queried: trimmed, lower-case, cut to <see cref="MaxValueLength"/>; null when blank.</summary>
    public static string? Normalize(string? value)
    {
        var trimmed = (value ?? string.Empty).Trim().ToLowerInvariant();
        if (trimmed.Length == 0)
        {
            return null;
        }

        return trimmed.Length <= MaxValueLength ? trimmed : trimmed[..MaxValueLength];
    }
}

/// <summary>
/// The privacy rule of the Insights API (architecture §13): a group smaller than the minimum group size is never
/// shown, neither as a current count nor as a past one.
/// </summary>
public static class SegmentPrivacy
{
    /// <summary>The smallest minimum a tenant can configure; a group of one would describe one visitor.</summary>
    public const int MinGroupSizeFloor = 2;

    /// <summary><paramref name="count"/> when it reaches <paramref name="minGroupSize"/>, otherwise null.</summary>
    public static int? Visible(long count, int minGroupSize) => count >= minGroupSize ? (int)Math.Min(count, int.MaxValue) : null;
}

/// <summary>Parses the <c>since</c> parameter of the Insights API.</summary>
public static class InsightsPeriod
{
    /// <summary>The period when none is given: the last 7 days.</summary>
    public const string DefaultSince = "7d";

    /// <summary>
    /// <c>since</c> as a point in time: a duration back from <paramref name="now"/> (<c>7d</c>, <c>24h</c>, <c>90m</c>)
    /// or an ISO 8601 date or time (<c>2026-12-17</c>, <c>2026-12-17T09:00:00Z</c>; no offset means UTC). It must lie
    /// before <paramref name="now"/> and at most <paramref name="maxLookback"/> back.
    /// </summary>
    public static bool TryParseSince(string? text, DateTimeOffset now, TimeSpan maxLookback, out DateTimeOffset since, out string? error)
    {
        since = default;
        error = null;
        var value = string.IsNullOrWhiteSpace(text) ? DefaultSince : text.Trim();
        if (TryParseDuration(value, out var duration))
        {
            since = now - duration;
        }
        else if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at))
        {
            since = at;
        }
        else
        {
            error = "since must be a duration such as 7d, 24h or 90m, or an ISO 8601 date or time.";
            return false;
        }

        if (since >= now)
        {
            error = "since must lie in the past.";
            return false;
        }

        if (now - since > maxLookback)
        {
            error = $"since may reach back at most {maxLookback.TotalDays.ToString("0.##", CultureInfo.InvariantCulture)} days.";
            return false;
        }

        return true;
    }

    private static bool TryParseDuration(string value, out TimeSpan duration)
    {
        duration = default;
        if (value.Length < 2 || !int.TryParse(value.AsSpan(0, value.Length - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var amount) || amount <= 0)
        {
            return false;
        }

        duration = char.ToLowerInvariant(value[^1]) switch
        {
            'd' => TimeSpan.FromDays(Math.Min(amount, 36_500)),
            'h' => TimeSpan.FromHours(Math.Min(amount, 876_000)),
            'm' => TimeSpan.FromMinutes(amount),
            _ => TimeSpan.Zero,
        };
        return duration > TimeSpan.Zero;
    }
}
