using System.ComponentModel;
using Memorith.Api.Authentication;
using Memorith.Core.Access;
using Memorith.Core.Insights;
using Memorith.Infrastructure.Insights;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace Memorith.Api.Insights;

/// <summary>
/// Memory insights (architecture §9, §13; T4d.9): how many visitors memory puts in each segment (one value of one
/// trait of the pack's trait map, the same projection the CDP sync sends), now and at the start of a period. Aggregates
/// only: never a guest id, a fact or a count below the tenant's minimum group size. Scope <c>insights:read</c>.
/// </summary>
public static class InsightsEndpoints
{
    private const string SinceDescription =
        "Start of the period: a duration back from now (7d, 24h, 90m) or an ISO 8601 date or time. Default 7d; at most Insights:MaxLookback (90 days) back.";

    public static IServiceCollection AddMemorithInsightsApi(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddMemorithInsightsReader(configuration);
        return services;
    }

    public static RouteGroupBuilder MapInsights(this RouteGroupBuilder v1)
    {
        ArgumentNullException.ThrowIfNull(v1);
        var insights = v1.MapGroup("/insights").WithTags("Insights");

        insights.MapGet("/segments", SegmentsAsync)
            .WithName("ListMemorySegments")
            .WithSummary("Visitor counts per trait value")
            .WithDescription(
                "For each value of each trait memory projects (or of one trait), the number of visitors in it now and at 'since', " +
                "largest first. Groups smaller than minGroupSize are never returned; a previous count below it is null, and such a " +
                "segment is marked isNew. Synthetic (persona) visitors never count. No guest ids or facts. Requires scope insights:read.")
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .RequireAuthorization(ApiScopes.InsightsRead);

        insights.MapGet("/trend", TrendAsync)
            .WithName("GetMemorySegmentTrend")
            .WithSummary("One segment's size over time")
            .WithDescription(
                "The number of visitors with trait = value at 'since', every day after it, and now. A count below minGroupSize is null. " +
                "Requires scope insights:read.")
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .RequireAuthorization(ApiScopes.InsightsRead);

        return v1;
    }

    private static async Task<Results<Ok<SegmentsResult>, ValidationProblem>> SegmentsAsync(
        [FromQuery, Description("One trait, e.g. travelParty (case-insensitive); omit for every trait.")] string? trait,
        [FromQuery, Description(SinceDescription)] string? since,
        HttpContext http,
        SegmentInsightsReader reader,
        InsightsTelemetry telemetry,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var tenantId = http.User.GetTenantId();
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var now = clock.GetUtcNow();
        string? canonical = null;
        if (!string.IsNullOrWhiteSpace(trait))
        {
            canonical = reader.ResolveTrait(tenantId, trait);
            if (canonical is null)
            {
                errors["trait"] = [UnknownTrait(reader, tenantId)];
            }
        }

        if (!InsightsPeriod.TryParseSince(since, now, reader.MaxLookback, out var from, out var sinceError))
        {
            errors["since"] = [sinceError!];
        }

        if (errors.Count > 0)
        {
            telemetry.Read("segments", "invalid");
            return TypedResults.ValidationProblem(errors);
        }

        var result = await reader.SegmentsAsync(tenantId, canonical, from, now, cancellationToken).ConfigureAwait(false);
        telemetry.Read("segments", "ok");
        return TypedResults.Ok(result);
    }

    private static async Task<Results<Ok<TrendResult>, ValidationProblem>> TrendAsync(
        [FromQuery, Description("The trait, e.g. travelParty (case-insensitive).")] string? trait,
        [FromQuery, Description("The value, e.g. friends (case-insensitive).")] string? value,
        [FromQuery, Description(SinceDescription)] string? since,
        HttpContext http,
        SegmentInsightsReader reader,
        InsightsTelemetry telemetry,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var tenantId = http.User.GetTenantId();
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var now = clock.GetUtcNow();
        string? canonical = null;
        if (string.IsNullOrWhiteSpace(trait))
        {
            errors["trait"] = ["trait is required."];
        }
        else if ((canonical = reader.ResolveTrait(tenantId, trait)) is null)
        {
            errors["trait"] = [UnknownTrait(reader, tenantId)];
        }

        var normalized = TraitSegments.Normalize(value);
        if (normalized is null)
        {
            errors["value"] = ["value is required."];
        }

        if (!InsightsPeriod.TryParseSince(since, now, reader.MaxLookback, out var from, out var sinceError))
        {
            errors["since"] = [sinceError!];
        }

        if (errors.Count > 0)
        {
            telemetry.Read("trend", "invalid");
            return TypedResults.ValidationProblem(errors);
        }

        var result = await reader.TrendAsync(tenantId, canonical!, normalized!, from, now, cancellationToken).ConfigureAwait(false);
        telemetry.Read("trend", "ok");
        return TypedResults.Ok(result);
    }

    private static string UnknownTrait(SegmentInsightsReader reader, Guid tenantId)
    {
        var traits = reader.TraitsOf(tenantId);
        return traits.Count == 0
            ? "The tenant's vertical pack has no traits to segment by."
            : $"Unknown trait; expected one of: {string.Join(", ", traits)}.";
    }
}
