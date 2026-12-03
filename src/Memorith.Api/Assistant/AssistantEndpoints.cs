using System.ComponentModel;
using System.Diagnostics;
using Memorith.Api.Authentication;
using Memorith.Api.Events;
using Memorith.Api.RateLimiting;
using Memorith.Core.Access;
using Memorith.Core.Ai;
using Memorith.Core.Intake;
using Memorith.Core.Memory;
using Memorith.Core.Signals;
using Memorith.Core.Verticals;
using Memorith.Infrastructure.Assistant;
using Memorith.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Memorith.Api.Assistant;

/// <summary>
/// The conversation path (architecture §3, T4d.5): <c>POST /v1/assistant/{guestRef}/turns</c>. The visitor's text goes
/// through the normal event intake as a CHAT signal (consent gate, dedupe on the turn id, email scrubbing), so it then
/// follows the memory path like any other chat transcript. The reply comes from the <c>Assistant</c> role with the
/// guest's active facts as context, and is never stored: only the visitor's words become facts. Nothing here reads or
/// writes the recommendation caches.
/// </summary>
public static class AssistantEndpoints
{
    /// <summary>Longest turn id. The signal's event id is <see cref="EventIdPrefix"/> plus the turn id, within the event id limit.</summary>
    public const int MaxTurnIdLength = EventValidator.MaxEventIdLength - 16;

    /// <summary>
    /// Prefix of the CHAT signal's event id, so turn ids live in their own namespace and never collide with the
    /// caller's event ids.
    /// </summary>
    public const string EventIdPrefix = "assistant:";

    internal const string ReasonBudgetExceeded = "budget_exceeded";
    internal const string ReasonAiUnavailable = "ai_unavailable";
    internal const string ReasonInvalidOutput = "invalid_output";

    private const string GuestRefKindDescription = "The kind of guestRef: browser_id (default), cdp_guest_ref or ordercloud_user.";

    public static IServiceCollection AddMemorithAssistant(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddOptions<AssistantOptions>()
            .Bind(configuration.GetSection(AssistantOptions.SectionName))
            .Validate(o => !string.IsNullOrWhiteSpace(o.FallbackReply), "Assistant:FallbackReply is required.")
            .Validate(o => o.MaxFacts >= 0, "Assistant:MaxFacts must not be negative.")
            .Validate(o => o.MaxTextLength is > 0 and <= EventValidator.MaxTextLength, $"Assistant:MaxTextLength must be between 1 and {EventValidator.MaxTextLength}.")
            .ValidateOnStart();
        services.AddSingleton<AssistantTelemetry>();
        services.AddSingleton<AssistantResponder>();
        return services;
    }

    public static RouteGroupBuilder MapAssistant(this RouteGroupBuilder v1)
    {
        ArgumentNullException.ThrowIfNull(v1);
        v1.MapPost("/assistant/{guestRef}/turns", PostTurnAsync)
            .WithName("PostAssistantTurn")
            .WithTags("Assistant")
            .WithSummary("Answer one message of the site's chat")
            .WithDescription(
                "Stores the visitor's text as a CHAT signal through the normal intake (consent gate, idempotent on turnId, " +
                "email addresses redacted) and answers it through the Assistant model role with the guest's active facts as " +
                "context. The reply is not stored. Outcomes: 'answered'; 'fallback' (message stored, but no model answer: the " +
                "fixed fallback text, reason budget_exceeded, ai_unavailable or invalid_output); 'duplicate' (a repeated " +
                "turnId: nothing stored, no model call, reply null); 'dropped' (no personalization consent or an erased " +
                "guest: nothing stored, no model call, reply null). An unknown guest is created, as for events. " +
                "Requires scope assistant:write.")
            .Accepts<AssistantTurnRequest>("application/json")
            .Produces<AssistantTurnResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .RequireAuthorization(ApiScopes.AssistantWrite)
            .RequireRateLimiting(ApiRateLimiting.AssistantPolicy);
        return v1;
    }

    private static async Task<Results<Ok<AssistantTurnResponse>, ValidationProblem>> PostTurnAsync(
        string guestRef,
        [FromQuery, Description(GuestRefKindDescription)] string? guestRefKind,
        [FromBody] AssistantTurnRequest request,
        HttpContext http,
        EventIntake intake,
        IGuestFinder guests,
        IVerticalPackProvider packs,
        AssistantResponder responder,
        MemorithDbContext db,
        IOptions<AssistantOptions> options,
        AssistantTelemetry telemetry,
        TimeProvider clock,
        ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        using var activity = AssistantTelemetry.ActivitySource.StartActivity("assistant.turn");
        var tenantId = http.User.GetTenantId();
        activity?.SetTag("memorith.tenant_id", tenantId);

        var settings = options.Value;
        var errors = Validate(guestRef, guestRefKind, request, settings, out var refKind);
        if (errors.Count > 0)
        {
            telemetry.Record(activity, "invalid");
            return TypedResults.ValidationProblem(errors);
        }

        var turnId = request.TurnId!.Trim();
        var text = request.Text!.Trim();
        var chat = new EventRequest
        {
            EventId = EventIdPrefix + turnId,
            Kind = EventKinds.Name(SignalKind.Chat),
            GuestRef = guestRef,
            GuestRefKind = refKind,
            SessionId = string.IsNullOrWhiteSpace(request.SessionId) ? null : request.SessionId.Trim(),
            Text = text,
            Consent = request.Consent,
        };

        // The same intake as POST /v1/events: consent first, then the guest and the signal in one transaction.
        var intakeResult = (await intake.IngestAsync(tenantId, [chat], [SignalKind.Chat], cancellationToken).ConfigureAwait(false)).Results[0];
        switch (intakeResult.Outcome)
        {
            case EventOutcome.Duplicate:
                telemetry.Record(activity, "duplicate");
                return TypedResults.Ok(new AssistantTurnResponse(turnId, AssistantTurnOutcome.Duplicate, null, null, []));
            case EventOutcome.Dropped:
                telemetry.Record(activity, "dropped", intakeResult.Reason);
                return TypedResults.Ok(new AssistantTurnResponse(turnId, AssistantTurnOutcome.Dropped, intakeResult.Reason, null, []));
        }

        // Stored. From here on the visitor always gets a reply: the model's, or the fixed fallback.
        var guest = await guests.FindAsync(tenantId, EventRequest.ToIdentityKind(refKind), guestRef.Trim(), cancellationToken).ConfigureAwait(false);
        var now = clock.GetUtcNow();
        var facts = guest is null || settings.MaxFacts == 0
            ? []
            : await db.MemoryFacts.AsNoTracking()
                .Where(f => f.TenantId == tenantId && f.GuestId == guest.Value.GuestId && f.Status == FactStatus.Active)
                .Where(f => f.ExpiresAt == null || f.ExpiresAt > now)
                .OrderByDescending(f => f.CreatedAt)
                .ThenByDescending(f => f.Id)
                .Take(settings.MaxFacts)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
        activity?.SetTag("memorith.assistant.facts", facts.Count);

        var started = Stopwatch.GetTimestamp();
        string? fallbackReason;
        try
        {
            // The model sees the same scrubbed text that was stored.
            var reply = await responder.ReplyAsync(tenantId, packs.Get(tenantId), EmailScrubber.RedactText(text), facts, now, cancellationToken)
                .ConfigureAwait(false);
            telemetry.RecordReplyDuration(Stopwatch.GetElapsedTime(started));
            telemetry.Record(activity, "answered");
            var used = reply.FactsUsed.Select(id => facts.First(f => f.Id == id)).Select(AssistantFactUsed.From).ToList();
            activity?.SetTag("memorith.assistant.facts_used", used.Count);
            return TypedResults.Ok(new AssistantTurnResponse(turnId, AssistantTurnOutcome.Answered, null, reply.Reply, used));
        }
        catch (BudgetExceededException ex)
        {
            activity?.AddException(ex);
            fallbackReason = ReasonBudgetExceeded;
        }
        catch (AssistantOutputException ex)
        {
            activity?.AddException(ex);
            fallbackReason = ReasonInvalidOutput;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Provider down after retries, a missing role or key: the stored message must not turn into a 500.
            activity?.AddException(ex);
            loggers.CreateLogger(typeof(AssistantEndpoints)).LogWarning(ex, "The Assistant model did not answer; the fallback reply was sent.");
            fallbackReason = ReasonAiUnavailable;
        }

        telemetry.RecordReplyDuration(Stopwatch.GetElapsedTime(started));
        telemetry.Record(activity, "fallback", fallbackReason);
        return TypedResults.Ok(new AssistantTurnResponse(turnId, AssistantTurnOutcome.Fallback, fallbackReason, settings.FallbackReply, []));
    }

    private static Dictionary<string, string[]> Validate(
        string guestRef, string? guestRefKind, AssistantTurnRequest? request, AssistantOptions settings, out GuestRefKind refKind)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        refKind = GuestRefKind.BrowserId;
        switch (guestRefKind)
        {
            case null or "browser_id":
                break;
            case "cdp_guest_ref":
                refKind = GuestRefKind.CdpGuestRef;
                break;
            case "ordercloud_user":
                refKind = GuestRefKind.OrdercloudUser;
                break;
            default:
                errors["guestRefKind"] = ["Must be browser_id, cdp_guest_ref or ordercloud_user."];
                break;
        }

        if (string.IsNullOrWhiteSpace(guestRef))
        {
            errors["guestRef"] = ["Required."];
        }
        else if (guestRef.Length > EventValidator.MaxGuestRefLength)
        {
            errors["guestRef"] = [$"At most {EventValidator.MaxGuestRefLength} characters."];
        }
        else if (!string.Equals(EmailScrubber.RedactText(guestRef), guestRef, StringComparison.Ordinal))
        {
            errors["guestRef"] = ["Must not be an email address."];
        }

        if (request is null)
        {
            errors["body"] = ["Required."];
            return errors;
        }

        if (string.IsNullOrWhiteSpace(request.TurnId))
        {
            errors["turnId"] = ["Required."];
        }
        else if (request.TurnId.Trim().Length > MaxTurnIdLength)
        {
            errors["turnId"] = [$"At most {MaxTurnIdLength} characters."];
        }

        if (string.IsNullOrWhiteSpace(request.Text))
        {
            errors["text"] = ["Required."];
        }
        else if (request.Text.Trim().Length > settings.MaxTextLength)
        {
            errors["text"] = [$"At most {settings.MaxTextLength} characters."];
        }

        if (request.SessionId is { Length: > EventValidator.MaxSessionIdLength })
        {
            errors["sessionId"] = [$"At most {EventValidator.MaxSessionIdLength} characters."];
        }

        return errors;
    }
}
