using System.ComponentModel;
using Memorith.Api.Authentication;
using Memorith.Api.RateLimiting;
using Memorith.Core.Access;
using Memorith.Core.Catalog;
using Memorith.Core.Guests;
using Memorith.Core.Recommendations;
using Memorith.Infrastructure.Recommendations;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace Memorith.Api.Recommendations;

/// <summary>
/// The read path (architecture §5.3, §6.1): <c>GET /v1/recommendations/{guestRef}</c>, called by the Sitecore
/// Personalize Connection and the head. No LLM call and no per-request rebuild: the guest's list comes from the session
/// cache, or is computed inline once on a miss (and cached); the current catalog rows are re-checked on every response.
/// </summary>
public static class RecommendationsEndpoints
{
    public const string DefaultSlot = "home";
    public const int DefaultLimit = 10;

    public static RouteGroupBuilder MapRecommendations(this RouteGroupBuilder v1)
    {
        ArgumentNullException.ThrowIfNull(v1);
        v1.MapGet("/recommendations/{guestRef}", GetAsync)
            .WithTags("Recommendations")
            .WithName("GetRecommendations")
            .WithSummary("Recommendations for a guest and a placement")
            .WithDescription(
                "Returns up to 'limit' products for the 'slot' placement. The guest's list comes from the session cache (source 'cache') " +
                "or is computed now and cached (source 'computed'); no LLM is called. A guest without a profile, or an unknown guestRef " +
                "(no guest is ever created), gets the tenant's popular items (source 'popular'), in the context product's category when " +
                "'context' is given. Every item is re-checked against the current catalog (active, in stock, price, the guest's filters). " +
                "With 'context' (the PDP product or last cart item), products often bought with it are blended in and the context product " +
                "itself is never returned. Requires scope recommendations:read.")
            .Produces<RecommendationsResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .RequireAuthorization(ApiScopes.RecommendationsRead)
            .RequireRateLimiting(ApiRateLimiting.RecommendationsPolicy);
        return v1;
    }

    private static async Task<Results<Ok<RecommendationsResponse>, ValidationProblem, ProblemHttpResult>> GetAsync(
        string guestRef,
        [FromQuery, Description("The placement: home (default), pdp, cart or another configured slot (lower-case letters, digits, '-', '_').")] string? slot,
        [FromQuery, Description("How many items, 1 to the slot's maximum (50 by default); default 10.")] int? limit,
        [FromQuery, Description("SKU of the product in view (PDP) or the last cart item: its co-purchase neighbours are blended in.")] string? context,
        [FromQuery, Description("The kind of guestRef: browser_id (default), cdp_guest_ref or ordercloud_user.")] string? guestRefKind,
        HttpContext http,
        RecommendationReader reader,
        IRecommendationSettingsProvider settings,
        CancellationToken cancellationToken)
    {
        var tenantId = http.User.GetTenantId();
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (!RecommendationSlots.TryNormalize(slot ?? DefaultSlot, out var slotName))
        {
            errors["slot"] = [$"Must be {RecommendationSlots.Rule}."];
        }

        var refKind = ParseGuestRefKind(guestRefKind, errors);
        if (context is not null && (string.IsNullOrWhiteSpace(context) || context.Trim().Length > CatalogFieldMapper.MaxSkuLength))
        {
            errors["context"] = [$"Must be a SKU of 1–{CatalogFieldMapper.MaxSkuLength} characters."];
        }

        var take = limit ?? DefaultLimit;
        if (errors.Count == 0)
        {
            var maxLimit = settings.Get(tenantId, slotName).MaxLimit;
            if (take < 1 || take > maxLimit)
            {
                errors["limit"] = [$"Must be between 1 and {maxLimit}."];
            }
        }

        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var result = await reader.ReadAsync(new RecommendationReadRequest(tenantId, refKind, guestRef, slotName, take, context?.Trim()), cancellationToken)
            .ConfigureAwait(false);
        if (result.Items is null)
        {
            return TypedResults.Problem(
                title: "Recommendations unavailable",
                detail: "The recommendation store is unavailable and no fallback list is cached; use default content.",
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        return TypedResults.Ok(RecommendationsResponse.From(result));
    }

    private static IdentityKind ParseGuestRefKind(string? value, Dictionary<string, string[]> errors)
    {
        switch (value)
        {
            case null or "browser_id":
                return IdentityKind.BrowserId;
            case "cdp_guest_ref":
                return IdentityKind.CdpGuestRef;
            case "ordercloud_user":
                return IdentityKind.OrdercloudUser;
            default:
                errors["guestRefKind"] = ["Must be browser_id, cdp_guest_ref or ordercloud_user."];
                return IdentityKind.BrowserId;
        }
    }
}
