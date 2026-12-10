using System.ComponentModel;
using System.Security.Claims;
using System.Text.Json;
using Memorith.Api.Authentication;
using Memorith.Api.Events;
using Memorith.Core.Access;
using Memorith.Core.Guests;
using Memorith.Core.Intake;
using Memorith.Core.Memory;
using Memorith.Infrastructure.Erasure;
using Memorith.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Memorith.Api.Erasure;

/// <summary>An erasure request, as the API shows it. Never the internal guest id.</summary>
/// <param name="ErasureId">The request's id; poll <c>GET /v1/erasures/{erasureId}</c>.</param>
/// <param name="Status"><c>pending</c> (the guest is blocked; the Workers are erasing) or <c>completed</c>.</param>
/// <param name="Cdp">
/// What happened in Sitecore CDP: <c>pending</c>, <c>cleared</c>, <c>nothing_synced</c>, <c>no_target</c>,
/// <c>not_configured</c>, <c>synthetic</c> or <c>failed</c> (CDP kept failing; Memorith's data was erased anyway).
/// </param>
/// <param name="RequestedAt">When the erasure was requested.</param>
/// <param name="CompletedAt">When the Workers finished, if they did.</param>
/// <param name="StatusUrl">Where to poll the status.</param>
public sealed record ErasureResponse(Guid ErasureId, string Status, string Cdp, DateTimeOffset RequestedAt, DateTimeOffset? CompletedAt, string StatusUrl)
{
    public static ErasureResponse From(ErasureRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new ErasureResponse(
            request.Id,
            Name(request.Status),
            Name(request.Cdp),
            request.RequestedAt,
            request.CompletedAt,
            ErasureEndpoints.StatusUrl(request.Id));
    }

    private static string Name<TEnum>(TEnum value)
        where TEnum : struct, Enum => JsonNamingPolicy.SnakeCaseLower.ConvertName(value.ToString());
}

/// <summary>
/// GDPR erasure (architecture §9, §13, diagram 18; T5.1): <c>POST /v1/guests/{guestRef}/erase</c> starts it and
/// <c>GET /v1/erasures/{erasureId}</c> reports it. Scope <c>guests:erase</c>.
/// </summary>
public static class ErasureEndpoints
{
    public static string StatusUrl(Guid erasureId) => $"/v1/erasures/{erasureId}";

    public static IServiceCollection AddMemorithErasureApi(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddMemorithErasureRequests(configuration);
        return services;
    }

    public static RouteGroupBuilder MapErasure(this RouteGroupBuilder v1)
    {
        ArgumentNullException.ThrowIfNull(v1);

        v1.MapPost("/guests/{guestRef}/erase", EraseAsync)
            .WithTags("Erasure")
            .WithName("EraseGuest")
            .WithSummary("Erase a guest (GDPR)")
            .WithDescription(
                "Marks the guest as being erased at once (its events are dropped, its memory and recommendations are no longer " +
                "served) and returns 202 with a status URL. The Workers then clear the memory* traits in Sitecore CDP, delete " +
                "the guest's facts, signals, profile, embeddings, consents, identity links and cached lists, including those of " +
                "guests merged into it, and keep a tombstone without PII. Asking again while it runs returns the same erasure. " +
                "An unknown guest returns 404; after erasure the reference resolves to nothing, so it is 404 too. Requires scope guests:erase.")
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .RequireAuthorization(ApiScopes.GuestsErase);

        v1.MapGet("/erasures/{erasureId:guid}", GetAsync)
            .WithTags("Erasure")
            .WithName("GetErasure")
            .WithSummary("The status of an erasure")
            .WithDescription("pending until the Workers have erased the guest, then completed. 404 for an unknown erasure. Requires scope guests:erase.")
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .RequireAuthorization(ApiScopes.GuestsErase);

        return v1;
    }

    private static async Task<Results<Accepted<ErasureResponse>, ValidationProblem, ProblemHttpResult>> EraseAsync(
        string guestRef,
        [FromQuery, Description(GuestReference.KindDescription)] string? guestRefKind,
        HttpContext http,
        IGuestFinder guests,
        IIdentityProviders identities,
        GuestErasureRequests erasures,
        CancellationToken cancellationToken)
    {
        var tenantId = http.User.GetTenantId();
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var reference = GuestReference.Resolve(identities.Get(tenantId), guestRefKind, guestRef, errors);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        // Not only active guests: a second request while the first runs returns the pending erasure.
        var guest = await guests.FindAsync(tenantId, reference!.Value.Kind, reference.Value.Value, cancellationToken).ConfigureAwait(false);
        if (guest is null)
        {
            return GuestNotFound();
        }

        var result = await erasures.RequestAsync(tenantId, guest.Value.GuestId, ActorOf(http.User), cancellationToken).ConfigureAwait(false);
        if (result.Request is not { } request)
        {
            return GuestNotFound();
        }

        return TypedResults.Accepted(StatusUrl(request.Id), ErasureResponse.From(request));
    }

    private static async Task<Results<Ok<ErasureResponse>, ProblemHttpResult>> GetAsync(
        Guid erasureId,
        HttpContext http,
        MemorithDbContext db,
        CancellationToken cancellationToken)
    {
        var tenantId = http.User.GetTenantId();
        var request = await db.ErasureRequests.AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == erasureId && r.TenantId == tenantId, cancellationToken)
            .ConfigureAwait(false);
        return request is null
            ? TypedResults.Problem(title: "Erasure not found", detail: "No erasure with this id in your tenant.", statusCode: StatusCodes.Status404NotFound)
            : TypedResults.Ok(ErasureResponse.From(request));
    }

    private static string ActorOf(ClaimsPrincipal user) =>
        FactActors.Api(user.FindFirstValue(ClaimTypes.Name) is { Length: > 0 } name ? name : user.FindFirstValue(ApiKeyDefaults.ClientClaim) ?? "unknown");

    private static ProblemHttpResult GuestNotFound() =>
        TypedResults.Problem(title: "Guest not found", detail: "No guest with this reference in your tenant.", statusCode: StatusCodes.Status404NotFound);
}
