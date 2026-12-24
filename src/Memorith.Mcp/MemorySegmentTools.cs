using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Memorith.Mcp;

/// <summary>
/// The Memorith MCP tools (T4d.9): what memory has learned about visitors as a whole, as counts per trait value. They
/// never see a visitor, a fact or a group below the tenant's minimum size; the Insights API leaves those out.
/// </summary>
[McpServerToolType]
public sealed class MemorySegmentTools(MemorithInsightsClient insights)
{
    [McpServerTool(Name = "list_memory_segments", Title = "List memory segments", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description(
        "Visitor segments Memorith's memory has found: for each trait (for example travelParty, diet, season, occasion) and value " +
        "(for example travelParty = friends), how many visitors are in it now and how many were at the start of the period. " +
        "Returns JSON: since, until, minGroupSize, traits (every trait you can ask about) and segments, largest first, each with " +
        "trait, value, count, previousCount, change and isNew. Groups smaller than minGroupSize are never returned; previousCount " +
        "is null when the segment was below minGroupSize then, and isNew marks a segment that has reached the minimum during the " +
        "period. Counts only: no visitor ids, names or facts.")]
    public async Task<string> ListMemorySegmentsAsync(
        [Description("Start of the period: a duration back from now such as 7d, 24h or 30d, or an ISO 8601 date. Default 7d.")] string? since = null,
        [Description("Only this trait, for example travelParty. Omit for every trait.")] string? trait = null,
        CancellationToken cancellationToken = default) =>
        await CallAsync(() => insights.SegmentsAsync(since, trait, cancellationToken)).ConfigureAwait(false);

    [McpServerTool(Name = "segment_trend", Title = "Segment trend", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description(
        "How one segment (trait = value, for example travelParty = friends) has grown: the number of visitors in it at the start " +
        "of the period, every day after it, and now. Returns JSON: trait, value, since, until, minGroupSize and points (at, count). " +
        "A count is null when the segment was smaller than minGroupSize at that time.")]
    public async Task<string> SegmentTrendAsync(
        [Description("The trait, for example travelParty.")] string trait,
        [Description("The value, for example friends.")] string value,
        [Description("Start of the period: a duration back from now such as 7d or 30d, or an ISO 8601 date. Default 7d.")] string? since = null,
        CancellationToken cancellationToken = default) =>
        await CallAsync(() => insights.TrendAsync(trait, value, since, cancellationToken)).ConfigureAwait(false);

    /// <summary>Turns an API refusal into a tool error the agent can read and act on.</summary>
    private static async Task<string> CallAsync(Func<Task<string>> call)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (InsightsApiException ex)
        {
            throw new McpException(ex.Message);
        }
        catch (HttpRequestException ex)
        {
            throw new McpException($"Memorith is not reachable: {ex.Message}");
        }
    }
}
