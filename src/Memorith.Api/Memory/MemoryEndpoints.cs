using System.ComponentModel;
using System.Diagnostics;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Memorith.Api.Authentication;
using Memorith.Core.Access;
using Memorith.Core.Ai;
using Memorith.Core.Guests;
using Memorith.Core.Intake;
using Memorith.Core.Memory;
using Memorith.Infrastructure.Memory;
using Memorith.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Memorith.Api.Memory;

/// <summary>
/// The Memory API (architecture §9): list, add and forget a guest's facts, and search them semantically.
/// The guest is addressed by an external reference (<c>guestRefKind</c>, default <c>browser_id</c>) and looked up
/// in the caller's tenant only; an unknown guest is 404 and is never created.
/// </summary>
public static class MemoryEndpoints
{
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 100;
    public const int DefaultSearchLimit = 10;
    public const int MaxSearchLimit = 50;
    public const int MaxSubjectLength = 128;
    public const int MaxPredicateLength = 64;
    public const int MaxTextLength = 1024;
    public const int MaxValueLength = 4096;

    private const string GuestRefKindDescription = "The kind of guestRef: browser_id (default), cdp_guest_ref or ordercloud_user.";

    public static IServiceCollection AddMemorithMemoryApi(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddMemorithAi(configuration);
        services.AddMemorithFactStore();
        services.AddSingleton<MemoryApiTelemetry>();
        services.ConfigureHttpJsonOptions(o => MemoryJson.AddFactEnumConverters(o.SerializerOptions));
        return services;
    }

    public static RouteGroupBuilder MapMemory(this RouteGroupBuilder v1)
    {
        ArgumentNullException.ThrowIfNull(v1);
        var guest = v1.MapGroup("/guests/{guestRef}").WithTags("Memory");

        guest.MapGet("/facts", ListFactsAsync)
            .WithName("ListFacts")
            .WithSummary("List a guest's facts")
            .WithDescription(
                "Newest first. By default only active facts; 'status' selects another status (or 'all'), 'type' filters by fact type. " +
                "Paged with 'offset' and 'limit' (1–100, default 50). An unknown guest returns 404. Requires scope memory:read.")
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .RequireAuthorization(ApiScopes.MemoryRead);

        guest.MapPost("/facts", AddFactAsync)
            .WithName("AddFact")
            .WithSummary("Add an explicit fact")
            .WithDescription(
                "Stores a fact the shopper stated (source 'explicit') as active, with its audit row and a MemoryChanged message, " +
                "in one transaction. Returns 201 with the new fact, or 200 with the existing one when an equal active fact " +
                "(type, subject, predicate, value) already holds. Needs personalization consent; sensitive categories (health, " +
                "religion, ethnicity, sexual orientation, political views, precise location) are refused with 422. " +
                "An unknown guest returns 404. Requires scope memory:write.")
            .Accepts<AddFactRequest>("application/json")
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .RequireAuthorization(ApiScopes.MemoryWrite);

        guest.MapDelete("/facts/{factId:guid}", DeleteFactAsync)
            .WithName("DeleteFact")
            .WithSummary("Forget a fact")
            .WithDescription(
                "Moves the fact to 'erased': its text, value and embedding are cleared, earlier audit rows of the fact lose " +
                "their snapshots, and a delete audit row and a MemoryChanged message are written in the same transaction. " +
                "204 also when the fact was already erased; 404 when the guest or the fact (for this guest) is unknown; 409 for a " +
                "fact that was never active. Requires scope memory:write.")
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .RequireAuthorization(ApiScopes.MemoryWrite);

        guest.MapPost("/search", SearchAsync)
            .WithName("SearchFacts")
            .WithSummary("Semantic search over a guest's active facts")
            .WithDescription(
                "Embeds the query (Embedding role) and returns the guest's active facts by cosine similarity. " +
                "An unknown guest returns 404. Requires scope memory:read.")
            .Accepts<SearchFactsRequest>("application/json")
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .RequireAuthorization(ApiScopes.MemoryRead);

        return v1;
    }

    private static async Task<Results<Ok<FactListResponse>, ValidationProblem, ProblemHttpResult>> ListFactsAsync(
        string guestRef,
        [FromQuery, Description(GuestRefKindDescription)] string? guestRefKind,
        [FromQuery, Description("A fact status (active by default), or 'all'.")] string? status,
        [FromQuery, Description("Only facts of this type: preference, constraint, attribute, intent, relationship or life_event.")] string? type,
        [FromQuery, Description("Facts to skip (default 0).")] int? offset,
        [FromQuery, Description("Page size, 1–100 (default 50).")] int? limit,
        HttpContext http,
        IGuestFinder guests,
        MemorithDbContext db,
        MemoryApiTelemetry telemetry,
        CancellationToken cancellationToken)
    {
        const string operation = "list";
        using var activity = MemoryApiTelemetry.ActivitySource.StartActivity("memory.facts.list");
        var tenantId = http.User.GetTenantId();
        activity?.SetTag("memorith.tenant_id", tenantId);

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var refKind = ParseGuestRefKind(guestRefKind, errors);
        FactStatus? statusFilter = FactStatus.Active;
        if (string.Equals(status, "all", StringComparison.OrdinalIgnoreCase))
        {
            statusFilter = null;
        }
        else if (status is not null)
        {
            statusFilter = ParseEnum<FactStatus>(status, "status", errors);
        }

        var typeFilter = type is null ? null : ParseEnum<FactType>(type, "type", errors);
        var skip = offset ?? 0;
        var take = limit ?? DefaultPageSize;
        if (skip < 0)
        {
            errors["offset"] = ["Must not be negative."];
        }

        if (take is < 1 or > MaxPageSize)
        {
            errors["limit"] = [$"Must be between 1 and {MaxPageSize}."];
        }

        if (errors.Count > 0)
        {
            telemetry.Record(activity, operation, "invalid");
            return TypedResults.ValidationProblem(errors);
        }

        var guest = await FindGuestAsync(guests, tenantId, refKind, guestRef, cancellationToken).ConfigureAwait(false);
        if (guest is null)
        {
            telemetry.Record(activity, operation, "guest_not_found");
            return GuestNotFound();
        }

        var query = db.MemoryFacts.AsNoTracking().Where(f => f.TenantId == tenantId && f.GuestId == guest.Value.GuestId);
        if (statusFilter is { } s)
        {
            query = query.Where(f => f.Status == s);
        }

        if (typeFilter is { } t)
        {
            query = query.Where(f => f.Type == t);
        }

        var page = await query
            .OrderByDescending(f => f.CreatedAt)
            .ThenByDescending(f => f.Id)
            .Skip(skip)
            .Take(take + 1)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var hasMore = page.Count > take;
        var items = page.Take(take).Select(FactResponse.From).ToList();
        activity?.SetTag("memorith.memory.facts", items.Count);
        telemetry.Record(activity, operation, "ok");
        return TypedResults.Ok(new FactListResponse(items, hasMore ? skip + take : null));
    }

    private static async Task<Results<Created<FactResponse>, Ok<FactResponse>, ValidationProblem, ProblemHttpResult>> AddFactAsync(
        string guestRef,
        [FromQuery, Description(GuestRefKindDescription)] string? guestRefKind,
        [FromBody] AddFactRequest request,
        HttpContext http,
        IGuestFinder guests,
        IConsentProvider consent,
        IFactWriter writer,
        MemoryApiTelemetry telemetry,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        const string operation = "add";
        using var activity = MemoryApiTelemetry.ActivitySource.StartActivity("memory.facts.add");
        var tenantId = http.User.GetTenantId();
        activity?.SetTag("memorith.tenant_id", tenantId);

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var refKind = ParseGuestRefKind(guestRefKind, errors);
        var fact = ValidateFact(request, clock.GetUtcNow(), errors);
        if (errors.Count > 0 || fact is null)
        {
            telemetry.Record(activity, operation, "invalid");
            return TypedResults.ValidationProblem(errors);
        }

        var guest = await FindGuestAsync(guests, tenantId, refKind, guestRef, cancellationToken).ConfigureAwait(false);
        if (guest is null)
        {
            telemetry.Record(activity, operation, "guest_not_found");
            return GuestNotFound();
        }

        var granted = await consent.IsGrantedAsync(
            new ConsentQuery(tenantId, refKind, guestRef.Trim(), ConsentPurpose.Personalization, request.Consent?.Personalization),
            cancellationToken).ConfigureAwait(false);
        if (!granted)
        {
            telemetry.Record(activity, operation, "no_consent");
            return Unprocessable("No personalization consent", "A fact is stored only with personalization consent (consent.personalization).", "no_consent");
        }

        if (SensitiveCategories.Detect(fact.Text, fact.Subject, fact.Predicate, fact.Value) is { } category)
        {
            telemetry.Record(activity, operation, "sensitive_category");
            var problem = Unprocessable("Sensitive category", "Facts in sensitive categories are never stored.", "sensitive_category");
            problem.ProblemDetails.Extensions["category"] = category;
            return problem;
        }

        FactWriteResult result;
        try
        {
            result = await writer.AddExplicitAsync(tenantId, guest.Value.GuestId, fact, ActorOf(http.User), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is BudgetExceededException or AiConfigurationException)
        {
            telemetry.Record(activity, operation, "ai_unavailable");
            return AiUnavailable(ex);
        }

        switch (result)
        {
            case { Outcome: FactWriteOutcome.Added, Fact: { } added }:
                telemetry.Record(activity, operation, "added");
                activity?.SetTag("memorith.fact_id", added.Id);
                return TypedResults.Created((string?)null, FactResponse.From(added));
            case { Outcome: FactWriteOutcome.Unchanged, Fact: { } existing }:
                telemetry.Record(activity, operation, "unchanged");
                activity?.SetTag("memorith.fact_id", existing.Id);
                return TypedResults.Ok(FactResponse.From(existing));
            default:
                telemetry.Record(activity, operation, "guest_not_found");
                return GuestNotFound();
        }
    }

    private static async Task<Results<NoContent, ValidationProblem, ProblemHttpResult>> DeleteFactAsync(
        string guestRef,
        Guid factId,
        [FromQuery, Description(GuestRefKindDescription)] string? guestRefKind,
        HttpContext http,
        IGuestFinder guests,
        IFactWriter writer,
        MemoryApiTelemetry telemetry,
        CancellationToken cancellationToken)
    {
        const string operation = "delete";
        using var activity = MemoryApiTelemetry.ActivitySource.StartActivity("memory.facts.delete");
        var tenantId = http.User.GetTenantId();
        activity?.SetTag("memorith.tenant_id", tenantId);
        activity?.SetTag("memorith.fact_id", factId);

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var refKind = ParseGuestRefKind(guestRefKind, errors);
        if (errors.Count > 0)
        {
            telemetry.Record(activity, operation, "invalid");
            return TypedResults.ValidationProblem(errors);
        }

        var guest = await FindGuestAsync(guests, tenantId, refKind, guestRef, cancellationToken).ConfigureAwait(false);
        if (guest is null)
        {
            telemetry.Record(activity, operation, "guest_not_found");
            return GuestNotFound();
        }

        var result = await writer.EraseAsync(tenantId, guest.Value.GuestId, factId, ActorOf(http.User), cancellationToken).ConfigureAwait(false);
        switch (result.Outcome)
        {
            case FactWriteOutcome.Erased:
                telemetry.Record(activity, operation, "erased");
                return TypedResults.NoContent();
            case FactWriteOutcome.AlreadyErased:
                telemetry.Record(activity, operation, "already_erased");
                return TypedResults.NoContent();
            case FactWriteOutcome.NotErasable:
                telemetry.Record(activity, operation, "not_erasable");
                return TypedResults.Problem(
                    title: "Fact cannot be erased",
                    detail: $"The fact is {JsonNamingPolicy.SnakeCaseLower.ConvertName(result.Fact!.Status.ToString())}; only facts that were active can be forgotten.",
                    statusCode: StatusCodes.Status409Conflict);
            default:
                telemetry.Record(activity, operation, "fact_not_found");
                return TypedResults.Problem(title: "Fact not found", statusCode: StatusCodes.Status404NotFound);
        }
    }

    private static async Task<Results<Ok<SearchFactsResponse>, ValidationProblem, ProblemHttpResult>> SearchAsync(
        string guestRef,
        [FromQuery, Description(GuestRefKindDescription)] string? guestRefKind,
        [FromBody] SearchFactsRequest request,
        HttpContext http,
        IGuestFinder guests,
        FactEmbedder embedder,
        FactSearch search,
        MemoryApiTelemetry telemetry,
        CancellationToken cancellationToken)
    {
        const string operation = "search";
        using var activity = MemoryApiTelemetry.ActivitySource.StartActivity("memory.search");
        var tenantId = http.User.GetTenantId();
        activity?.SetTag("memorith.tenant_id", tenantId);

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var refKind = ParseGuestRefKind(guestRefKind, errors);
        var limit = request?.Limit ?? DefaultSearchLimit;
        var minScore = request?.MinScore;
        if (string.IsNullOrWhiteSpace(request?.Query))
        {
            errors["query"] = ["Required."];
        }
        else if (request.Query.Length > MaxTextLength)
        {
            errors["query"] = [$"At most {MaxTextLength} characters."];
        }

        if (limit is < 1 or > MaxSearchLimit)
        {
            errors["limit"] = [$"Must be between 1 and {MaxSearchLimit}."];
        }

        if (minScore is { } min && (double.IsNaN(min) || min is < 0.0 or > 1.0))
        {
            errors["minScore"] = ["Must be between 0.0 and 1.0."];
        }

        if (errors.Count > 0)
        {
            telemetry.Record(activity, operation, "invalid");
            return TypedResults.ValidationProblem(errors);
        }

        var guest = await FindGuestAsync(guests, tenantId, refKind, guestRef, cancellationToken).ConfigureAwait(false);
        if (guest is null)
        {
            telemetry.Record(activity, operation, "guest_not_found");
            return GuestNotFound();
        }

        ReadOnlyMemory<float> vector;
        try
        {
            vector = await embedder.EmbedAsync(tenantId, request!.Query!, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is BudgetExceededException or AiConfigurationException)
        {
            telemetry.Record(activity, operation, "ai_unavailable");
            return AiUnavailable(ex);
        }

        var hits = await search.SearchAsync(tenantId, guest.Value.GuestId, vector, limit, minScore, cancellationToken).ConfigureAwait(false);
        telemetry.RecordSearchHits(hits.Count);
        telemetry.Record(activity, operation, "ok");
        return TypedResults.Ok(new SearchFactsResponse([.. hits.Select(h => new FactSearchHitResponse(FactResponse.From(h.Fact), h.Score))]));
    }

    /// <summary>The active guest behind the reference in the tenant; null when unknown, merged away without a target, or being erased.</summary>
    private static async Task<GuestResolution?> FindGuestAsync(IGuestFinder guests, Guid tenantId, IdentityKind kind, string guestRef, CancellationToken cancellationToken)
    {
        var guest = await guests.FindAsync(tenantId, kind, guestRef, cancellationToken).ConfigureAwait(false);
        return guest is { Status: GuestStatus.Active } ? guest : null;
    }

    private static ExplicitFact? ValidateFact(AddFactRequest? request, DateTimeOffset now, Dictionary<string, string[]> errors)
    {
        if (request is null)
        {
            errors["body"] = ["Required."];
            return null;
        }

        if (request.Type is null)
        {
            errors["type"] = ["Required."];
        }

        RequireText(request.Subject, "subject", MaxSubjectLength, errors);
        RequireText(request.Predicate, "predicate", MaxPredicateLength, errors);
        RequireText(request.Text, "text", MaxTextLength, errors);

        string? value = null;
        if (request.Value is null)
        {
            errors["value"] = ["Required (any JSON value except null)."];
        }
        else
        {
            var copy = request.Value.DeepClone();
            if (copy is JsonValue scalar && scalar.TryGetValue<string>(out var text))
            {
                copy = JsonValue.Create(EmailScrubber.RedactText(text));
            }
            else
            {
                EmailScrubber.Scrub(copy);
            }

            value = copy.ToJsonString();
            if (value.Length > MaxValueLength)
            {
                errors["value"] = [$"At most {MaxValueLength} characters of JSON."];
            }
        }

        var confidence = request.Confidence ?? 1.0;
        if (double.IsNaN(confidence) || confidence is < 0.0 or > 1.0)
        {
            errors["confidence"] = ["Must be between 0.0 and 1.0."];
        }

        if (request.ExpiresAt is { } expiresAt && expiresAt <= now)
        {
            errors["expiresAt"] = ["Must be in the future."];
        }

        if (errors.Count > 0)
        {
            return null;
        }

        return new ExplicitFact(
            request.Type!.Value,
            request.Subject!.Trim(),
            request.Predicate!.Trim(),
            value!,
            EmailScrubber.RedactText(request.Text!.Trim()),
            confidence,
            request.ExpiresAt?.ToUniversalTime());
    }

    private static void RequireText(string? value, string field, int maxLength, Dictionary<string, string[]> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            errors[field] = ["Required."];
        }
        else if (value.Trim().Length > maxLength)
        {
            errors[field] = [$"At most {maxLength} characters."];
        }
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

    private static TEnum? ParseEnum<TEnum>(string value, string field, Dictionary<string, string[]> errors)
        where TEnum : struct, Enum
    {
        foreach (var candidate in Enum.GetValues<TEnum>())
        {
            if (string.Equals(JsonNamingPolicy.SnakeCaseLower.ConvertName(candidate.ToString()), value, StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }

        errors[field] = [$"Must be one of: {string.Join(", ", Enum.GetNames<TEnum>().Select(JsonNamingPolicy.SnakeCaseLower.ConvertName))}."];
        return null;
    }

    private static string ActorOf(ClaimsPrincipal user) =>
        FactActors.Api(user.FindFirstValue(ClaimTypes.Name) is { Length: > 0 } name ? name : user.FindFirstValue(ApiKeyDefaults.ClientClaim) ?? "unknown");

    private static ProblemHttpResult GuestNotFound() =>
        TypedResults.Problem(title: "Guest not found", detail: "No guest with this reference in your tenant.", statusCode: StatusCodes.Status404NotFound);

    private static ProblemHttpResult Unprocessable(string title, string detail, string reason) =>
        TypedResults.Problem(
            title: title,
            detail: detail,
            statusCode: StatusCodes.Status422UnprocessableEntity,
            extensions: new Dictionary<string, object?> { ["reason"] = reason });

    private static ProblemHttpResult AiUnavailable(Exception ex)
    {
        Activity.Current?.AddException(ex);
        return TypedResults.Problem(
            title: "Embedding unavailable",
            detail: ex is BudgetExceededException
                ? "The tenant's daily AI budget is used up; try again later."
                : "The Embedding model role is not available.",
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }
}
