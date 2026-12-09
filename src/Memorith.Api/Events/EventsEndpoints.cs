using Memorith.Api.Authentication;
using Memorith.Api.RateLimiting;
using Memorith.Core.Access;
using Memorith.Core.Guests;
using Memorith.Core.Verticals;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Memorith.Api.Events;

/// <summary>The <c>Events</c> configuration section.</summary>
public sealed class EventsOptions
{
    public const string SectionName = "Events";

    /// <summary>Most events in one request.</summary>
    public int MaxBatchSize { get; set; } = 100;

    /// <summary>Largest request body in bytes.</summary>
    public long MaxRequestBytes { get; set; } = 1024 * 1024;
}

public static class EventsEndpoints
{
    public static IServiceCollection AddMemorithEvents(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<EventsOptions>()
            .Bind(configuration.GetSection(EventsOptions.SectionName))
            .Validate(o => o.MaxBatchSize > 0 && o.MaxRequestBytes > 0, "Events:MaxBatchSize and Events:MaxRequestBytes must be above zero.")
            .ValidateOnStart();
        services.AddSingleton<EventsTelemetry>();
        services.AddScoped<EventIntake>();
        return services;
    }

    public static RouteGroupBuilder MapEvents(this RouteGroupBuilder v1, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(v1);
        ArgumentNullException.ThrowIfNull(configuration);
        var maxBytes = configuration.GetSection(EventsOptions.SectionName).Get<EventsOptions>()?.MaxRequestBytes ?? new EventsOptions().MaxRequestBytes;

        v1.MapPost("/events", PostEventsAsync)
            .WithName("PostEvents")
            .WithTags("Events")
            .WithSummary("Record one event or a batch of events")
            .WithDescription(
                "The body is one event object or an array of them. Idempotent by eventId within the caller's tenant: " +
                "a repeat returns 202 with outcome 'duplicate' and stores nothing. Events without personalization consent " +
                "are dropped (outcome 'dropped', reason 'no_consent'). 'identifiers' link the visitor to the tenant's identity " +
                "providers (for example email or membershipId); an identity another guest holds merges the two. Plain email " +
                "addresses are never stored: 'email' is hashed (SHA-256) and addresses inside 'data' and 'text' are hashed or " +
                "redacted. Requires scope events:write.")
            .Accepts<EventBatch>("application/json")
            .Produces<EventsAcceptedResponse>(StatusCodes.Status202Accepted)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .RequireAuthorization(ApiScopes.EventsWrite)
            .RequireRateLimiting(ApiRateLimiting.EventsPolicy)
            .WithMetadata(new RequestSizeLimitAttribute(maxBytes));
        return v1;
    }

    private static async Task<Results<Accepted<EventsAcceptedResponse>, ValidationProblem>> PostEventsAsync(
        [FromBody] EventBatch batch,
        HttpContext http,
        EventIntake intake,
        IOptions<EventsOptions> options,
        IVerticalPackProvider packs,
        IIdentityProviders identities,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        // The tenant's pack may define kind aliases (BOOKING → ORDER) and its settings the identity providers, so
        // kinds, guest references and identifiers are resolved per tenant.
        var tenantId = http.User.GetTenantId();
        var errors = EventValidator.Validate(
            batch, options.Value.MaxBatchSize, clock.GetUtcNow(), packs.Get(tenantId), identities.Get(tenantId), out var resolved);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var response = await intake.IngestAsync(tenantId, batch.Events, resolved, cancellationToken).ConfigureAwait(false);
        return TypedResults.Accepted((string?)null, response);
    }
}
