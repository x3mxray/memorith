using System.ComponentModel;
using Memorith.Core.Insights;
using Memorith.Core.Verticals;
using Memorith.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Memorith.Infrastructure.Insights;

/// <summary>One segment's size now and at the start of the period.</summary>
/// <param name="Trait">The trait, e.g. <c>travelParty</c> (the CDP key is the prefix plus this name, <c>memoryTravelParty</c>).</param>
/// <param name="Value">The value, lower-case, e.g. <c>friends</c>.</param>
/// <param name="Count">Guests in the segment now. Never below <c>minGroupSize</c>.</param>
/// <param name="PreviousCount">Guests in the segment at <c>since</c>; null when that was below <c>minGroupSize</c> (including zero).</param>
/// <param name="Change"><c>Count - PreviousCount</c>; null when the previous count is hidden.</param>
/// <param name="IsNew">True when the segment was below <c>minGroupSize</c> at <c>since</c> and has reached it since.</param>
public sealed record SegmentInsight(
    string Trait,
    string Value,
    int Count,
    int? PreviousCount,
    int? Change,
    bool IsNew);

/// <summary>Segment sizes for a period: aggregates only, never a guest id or a fact.</summary>
public sealed record SegmentsResult(
    [property: Description("Start of the period; PreviousCount is the size at this time.")] DateTimeOffset Since,
    [property: Description("End of the period (the time of the request); Count is the size at this time.")] DateTimeOffset Until,
    [property: Description("Groups smaller than this are never returned, as current or previous counts.")] int MinGroupSize,
    [property: Description("Every trait the tenant's memory can segment by.")] IReadOnlyList<string> Traits,
    [property: Description("Segments with at least MinGroupSize guests now, largest first.")] IReadOnlyList<SegmentInsight> Segments);

/// <summary>A segment's size at one point in time.</summary>
/// <param name="At">The point in time.</param>
/// <param name="Count">Guests in the segment then; null when below <c>minGroupSize</c> (including zero).</param>
public sealed record TrendPoint(DateTimeOffset At, int? Count);

/// <summary>One segment's size over a period, one point a day plus the end of the period.</summary>
public sealed record TrendResult(string Trait, string Value, DateTimeOffset Since, DateTimeOffset Until, int MinGroupSize, IReadOnlyList<TrendPoint> Points);

/// <summary>
/// Reads the memory aggregates behind <c>GET /v1/insights/segments</c> and <c>GET /v1/insights/trend</c> (architecture §9,
/// §13; T4d.9) from <c>trait_membership</c>. Every count below the tenant's minimum group size is left out or returned as
/// null, so no answer describes a small group of visitors. Synthetic guests never count. Raw SQL, so the tenant is
/// written out on every table.
/// </summary>
public sealed class SegmentInsightsReader(MemorithDbContext db, IVerticalPackProvider packs, IOptions<InsightsOptions> options, InsightsTelemetry telemetry)
{
    /// <summary>The traits the tenant's pack segments by (<see cref="TraitSegments.Of"/>), in pack order.</summary>
    public IReadOnlyList<string> TraitsOf(Guid tenantId) => [.. TraitSegments.Of(packs.Get(tenantId)).Select(t => t.Key)];

    /// <summary>The pack's spelling of <paramref name="trait"/> (case-insensitive), or null for a trait the pack doesn't segment by.</summary>
    public string? ResolveTrait(Guid tenantId, string trait) =>
        TraitsOf(tenantId).FirstOrDefault(t => string.Equals(t, trait?.Trim(), StringComparison.OrdinalIgnoreCase));

    public int MinGroupSizeFor(Guid tenantId) => options.Value.MinGroupSizeFor(tenantId);

    public TimeSpan MaxLookback => options.Value.MaxLookback;

    /// <summary>Segments of <paramref name="trait"/> (or of every trait when null) at <paramref name="until"/>, compared with <paramref name="since"/>.</summary>
    public async Task<SegmentsResult> SegmentsAsync(Guid tenantId, string? trait, DateTimeOffset since, DateTimeOffset until, CancellationToken cancellationToken)
    {
        using var activity = InsightsTelemetry.ActivitySource.StartActivity("insights.segments");
        activity?.SetTag("memorith.tenant_id", tenantId);
        activity?.SetTag("memorith.insights.trait", trait);
        var all = TraitsOf(tenantId);
        var traits = trait is null ? all.ToArray() : [trait];
        var min = MinGroupSizeFor(tenantId);
        var rows = traits.Length == 0
            ? []
            : await db.Database.SqlQuery<SegmentCountRow>($"""
                SELECT m.trait AS "Trait", m.value AS "Value",
                       count(*) FILTER (WHERE m.valid_from <= {until} AND (m.valid_to IS NULL OR m.valid_to > {until})) AS "Now",
                       count(*) FILTER (WHERE m.valid_from <= {since} AND (m.valid_to IS NULL OR m.valid_to > {since})) AS "Then"
                FROM trait_membership m
                JOIN guest g ON g.id = m.guest_id AND g.tenant_id = {tenantId} AND NOT g.is_synthetic
                WHERE m.tenant_id = {tenantId} AND m.trait = ANY({traits})
                  AND m.valid_from <= {until} AND (m.valid_to IS NULL OR m.valid_to > {since})
                GROUP BY m.trait, m.value
                """).ToListAsync(cancellationToken).ConfigureAwait(false);

        var segments = new List<SegmentInsight>();
        foreach (var row in rows)
        {
            if (SegmentPrivacy.Visible(row.Now, min) is not { } now)
            {
                continue;
            }

            var previous = SegmentPrivacy.Visible(row.Then, min);
            segments.Add(new SegmentInsight(row.Trait, row.Value, now, previous, now - previous, previous is null));
        }

        var suppressed = rows.Count - segments.Count;
        telemetry.Suppressed("segments", suppressed);
        activity?.SetTag("memorith.insights.segments", segments.Count);
        activity?.SetTag("memorith.insights.suppressed", suppressed);
        return new SegmentsResult(
            since,
            until,
            min,
            all,
            [.. segments.OrderByDescending(s => s.Count).ThenBy(s => s.Trait, StringComparer.Ordinal).ThenBy(s => s.Value, StringComparer.Ordinal)]);
    }

    /// <summary>The size of <paramref name="trait"/> = <paramref name="value"/> at <paramref name="since"/>, every day after it, and at <paramref name="until"/>.</summary>
    public async Task<TrendResult> TrendAsync(Guid tenantId, string trait, string value, DateTimeOffset since, DateTimeOffset until, CancellationToken cancellationToken)
    {
        using var activity = InsightsTelemetry.ActivitySource.StartActivity("insights.trend");
        activity?.SetTag("memorith.tenant_id", tenantId);
        activity?.SetTag("memorith.insights.trait", trait);
        var min = MinGroupSizeFor(tenantId);
        var points = new List<DateTimeOffset>();
        for (var at = since; at < until; at = at.AddDays(1))
        {
            points.Add(at.ToUniversalTime());
        }

        points.Add(until.ToUniversalTime());
        var times = points.ToArray();
        var rows = await db.Database.SqlQuery<TrendRow>($"""
            SELECT p.at AS "At", count(m.id) AS "Count"
            FROM unnest({times}) AS p(at)
            LEFT JOIN trait_membership m
              ON m.tenant_id = {tenantId} AND m.trait = {trait} AND m.value = {value}
             AND m.valid_from <= p.at AND (m.valid_to IS NULL OR m.valid_to > p.at)
             AND EXISTS (SELECT 1 FROM guest g WHERE g.id = m.guest_id AND g.tenant_id = {tenantId} AND NOT g.is_synthetic)
            GROUP BY p.at
            ORDER BY p.at
            """).ToListAsync(cancellationToken).ConfigureAwait(false);

        var result = rows.Select(r => new TrendPoint(r.At, SegmentPrivacy.Visible(r.Count, min))).ToList();
        var suppressed = result.Count(p => p.Count is null);
        telemetry.Suppressed("trend", suppressed);
        activity?.SetTag("memorith.insights.points", result.Count);
        activity?.SetTag("memorith.insights.suppressed", suppressed);
        return new TrendResult(trait, value, since, until, min, result);
    }
}

/// <summary>A row of the segments query (an unmapped <c>SqlQuery</c> type).</summary>
internal sealed class SegmentCountRow
{
    public string Trait { get; set; } = string.Empty;

    public string Value { get; set; } = string.Empty;

    public long Now { get; set; }

    public long Then { get; set; }
}

/// <summary>A row of the trend query (an unmapped <c>SqlQuery</c> type).</summary>
internal sealed class TrendRow
{
    public DateTimeOffset At { get; set; }

    public long Count { get; set; }
}
