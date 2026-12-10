using System.Diagnostics;
using Memorith.Api.Authentication;
using Memorith.Api.Events;
using Memorith.Api.RateLimiting;
using Memorith.Core.Access;
using Memorith.Core.Ai;
using Memorith.Core.Catalog;
using Memorith.Core.Guests;
using Memorith.Core.Intake;
using Memorith.Core.Signals;
using Memorith.Core.Verticals;
using Memorith.Infrastructure.Ask;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Memorith.Api.Ask;

/// <summary>
/// <c>POST /v1/ask</c> (T4d.11): answers a visitor's question from the tenant's catalog, with numbered citations, through
/// the <c>Ask</c> model role. Stateless by default: the question is neither stored nor logged. Only with a guest and
/// personalization consent is it also stored as a CHAT signal through the normal intake, as the assistant does, so
/// it feeds the visitor's memory. Nothing here reads or writes the recommendation caches.
/// </summary>
public static class AskEndpoints
{
    /// <summary>Longest question id. The signal's event id is <see cref="EventIdPrefix"/> plus the id, within the event id limit.</summary>
    public const int MaxQuestionIdLength = EventValidator.MaxEventIdLength - 16;

    /// <summary>Prefix of a stored question's event id, so question ids never collide with event or turn ids.</summary>
    public const string EventIdPrefix = "ask:";

    /// <summary>Longest locale (a BCP 47 tag such as <c>en-GB</c>).</summary>
    public const int MaxLocaleLength = 35;

    internal const string ReasonBudgetExceeded = "budget_exceeded";
    internal const string ReasonAiUnavailable = "ai_unavailable";
    internal const string ReasonInvalidOutput = "invalid_output";
    internal const string ReasonNoCatalog = "no_catalog";

    public static IServiceCollection AddMemorithAsk(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddOptions<AskOptions>()
            .Bind(configuration.GetSection(AskOptions.SectionName))
            .Validate(o => o.IsValid(out _), "Ask: FallbackAnswer is required, MaxQuestionLength 1–2000, MaxItems ≥ 1, MaxCatalogChars ≥ 1000, MaxValueLength and SnippetLength ≥ 20, MaxExtraCitations ≥ 0.")
            .ValidateOnStart();

        // The catalog's embedding fields and filterable attributes are the default Ask fields. Read once into a fresh
        // instance, as the recommendations do (binding the registered CatalogOptions again would append to its lists).
        var catalog = configuration.GetSection(CatalogOptions.SectionName).Get<CatalogOptions>() ?? new CatalogOptions();
        services.AddSingleton(sp => new AskCatalogBuilder(sp.GetRequiredService<IOptions<AskOptions>>().Value, catalog));
        services.AddScoped<AskCatalogLoader>();
        services.AddSingleton<AskResponder>();
        services.AddSingleton<AskTelemetry>();
        return services;
    }

    public static RouteGroupBuilder MapAsk(this RouteGroupBuilder v1)
    {
        ArgumentNullException.ThrowIfNull(v1);
        v1.MapPost("/ask", PostAskAsync)
            .WithName("PostAsk")
            .WithTags("Ask")
            .WithSummary("Answer a visitor's question from the catalog, with numbered citations")
            .WithDescription(
                "Answers from the tenant's active catalog items only, through the Ask model role. The [n] markers in 'answer' " +
                "index 'citations' (1-based); an item that belongs to another (a hotel option of a destination) is cited with " +
                "that item's page. 'covered' is false when the catalog doesn't answer the question: the answer says so and the " +
                "citations are the closest items. Outcomes: 'answered', or 'fallback' (the fixed fallback text, no citations; " +
                "reason budget_exceeded, ai_unavailable, invalid_output or no_catalog). Stateless: the question is not stored or " +
                "logged, unless a guestRef with personalization consent is given; then it is also stored as a CHAT signal " +
                "(idempotent on questionId) and 'stored' is true. Requires scope ask:write.")
            .Accepts<AskRequest>("application/json")
            .Produces<AskResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .RequireAuthorization(ApiScopes.AskWrite)
            .RequireRateLimiting(ApiRateLimiting.AskPolicy);
        return v1;
    }

    private static async Task<Results<Ok<AskResponse>, ValidationProblem>> PostAskAsync(
        [FromBody] AskRequest request,
        HttpContext http,
        EventIntake intake,
        IVerticalPackProvider packs,
        IIdentityProviders identities,
        AskCatalogLoader loader,
        AskCatalogBuilder builder,
        AskResponder responder,
        IOptions<AskOptions> options,
        AskTelemetry telemetry,
        TimeProvider clock,
        ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        using var activity = AskTelemetry.ActivitySource.StartActivity("ask.question");
        var tenantId = http.User.GetTenantId();
        activity?.SetTag("memorith.tenant_id", tenantId);

        var settings = options.Value;
        var errors = Validate(identities.Get(tenantId), request, settings, out var reference);
        if (errors.Count > 0)
        {
            telemetry.Record(activity, "invalid");
            return TypedResults.ValidationProblem(errors);
        }

        // The model and the signal both get the question with email addresses redacted. It is never logged.
        var question = EmailScrubber.RedactText(request.Q!.Trim());
        var locale = string.IsNullOrWhiteSpace(request.Locale) ? null : request.Locale.Trim();

        var stored = false;
        if (reference is { } guest)
        {
            stored = await StoreAsync(intake, tenantId, request, guest, question, cancellationToken).ConfigureAwait(false);
        }

        activity?.SetTag("memorith.ask.stored", stored);

        var products = await loader.LoadAsync(tenantId, settings.ItemKinds, settings.MaxItems, cancellationToken).ConfigureAwait(false);
        var catalog = builder.Build(products);
        activity?.SetTag("memorith.ask.catalog_items", catalog.Items.Count);
        activity?.SetTag("memorith.ask.catalog_truncated", catalog.Truncated);
        if (catalog.Truncated)
        {
            LogTruncated(loggers, tenantId, catalog.Items.Count);
        }

        if (catalog.Items.Count == 0)
        {
            telemetry.Record(activity, "fallback", ReasonNoCatalog);
            return TypedResults.Ok(new AskResponse(AskOutcome.Fallback, ReasonNoCatalog, settings.FallbackAnswer, null, [], stored));
        }

        var started = Stopwatch.GetTimestamp();
        string fallbackReason;
        try
        {
            var answer = await responder.AnswerAsync(
                    tenantId, packs.Get(tenantId), catalog, question, locale, clock.GetUtcNow(), settings.MaxExtraCitations, cancellationToken)
                .ConfigureAwait(false);
            telemetry.RecordAnswerDuration(Stopwatch.GetElapsedTime(started));
            telemetry.Record(activity, "answered", covered: answer.Covered);
            activity?.SetTag("memorith.ask.citations", answer.Citations.Count);
            var citations = answer.Citations
                .Select((item, i) => new AskCitation(i + 1, item.ItemId, item.Kind, item.Title, item.Url, item.Snippet))
                .ToList();
            return TypedResults.Ok(new AskResponse(AskOutcome.Answered, null, answer.Answer, answer.Covered, citations, stored));
        }
        catch (BudgetExceededException ex)
        {
            activity?.AddException(ex);
            fallbackReason = ReasonBudgetExceeded;
        }
        catch (AskOutputException ex)
        {
            activity?.AddException(ex);
            fallbackReason = ReasonInvalidOutput;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Provider down after retries, a missing role or key: the site gets the fallback, never a 500.
            activity?.AddException(ex);
            loggers.CreateLogger(typeof(AskEndpoints)).LogWarning(ex, "The Ask model did not answer; the fallback answer was sent.");
            fallbackReason = ReasonAiUnavailable;
        }

        telemetry.RecordAnswerDuration(Stopwatch.GetElapsedTime(started));
        telemetry.Record(activity, "fallback", fallbackReason);
        return TypedResults.Ok(new AskResponse(AskOutcome.Fallback, fallbackReason, settings.FallbackAnswer, null, [], stored));
    }

    /// <summary>
    /// Stores the question as a CHAT signal through the same intake as <c>POST /v1/events</c> (consent gate, guest
    /// resolved or created, dedupe on the question id). Returns whether it was stored.
    /// </summary>
    private static async Task<bool> StoreAsync(
        EventIntake intake, Guid tenantId, AskRequest request, (IdentityKind Kind, string Value) guest, string question, CancellationToken cancellationToken)
    {
        var questionId = string.IsNullOrWhiteSpace(request.QuestionId) ? Guid.CreateVersion7().ToString("N") : request.QuestionId.Trim();
        var chat = new EventRequest
        {
            EventId = EventIdPrefix + questionId,
            Kind = EventKinds.Name(SignalKind.Chat),
            GuestRef = request.GuestRef,
            GuestRefKind = guest.Kind.Name,
            SessionId = string.IsNullOrWhiteSpace(request.SessionId) ? null : request.SessionId.Trim(),
            Text = question,
            Consent = request.Consent,
        };
        var resolved = new ResolvedEvent(SignalKind.Chat, guest.Kind, guest.Value, []);
        var result = (await intake.IngestAsync(tenantId, [chat], [resolved], cancellationToken).ConfigureAwait(false)).Results[0];
        return result.Outcome == EventOutcome.Accepted;
    }

    private static Dictionary<string, string[]> Validate(
        IdentityProviderSet providers, AskRequest? request, AskOptions settings, out (IdentityKind Kind, string Value)? reference)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        reference = null;
        if (request is null)
        {
            errors["body"] = ["Required."];
            return errors;
        }

        if (string.IsNullOrWhiteSpace(request.Q))
        {
            errors["q"] = ["Required."];
        }
        else if (request.Q.Trim().Length > settings.MaxQuestionLength)
        {
            errors["q"] = [$"At most {settings.MaxQuestionLength} characters."];
        }

        if (!string.IsNullOrWhiteSpace(request.Locale) && !IsLocale(request.Locale.Trim()))
        {
            errors["locale"] = [$"A language tag such as en or en-GB (letters, digits and '-', at most {MaxLocaleLength} characters)."];
        }

        if (!string.IsNullOrWhiteSpace(request.GuestRef))
        {
            reference = GuestReference.Resolve(providers, request.GuestRefKind, request.GuestRef, errors);
        }
        else if (!string.IsNullOrWhiteSpace(request.GuestRefKind))
        {
            errors["guestRef"] = ["Required with guestRefKind."];
        }

        if (request.QuestionId is { } questionId && questionId.Trim().Length > MaxQuestionIdLength)
        {
            errors["questionId"] = [$"At most {MaxQuestionIdLength} characters."];
        }

        if (request.SessionId is { Length: > EventValidator.MaxSessionIdLength })
        {
            errors["sessionId"] = [$"At most {EventValidator.MaxSessionIdLength} characters."];
        }

        return errors;
    }

    // The locale goes into the prompt outside the question's delimiters, so only a plain language tag is accepted.
    private static bool IsLocale(string value) =>
        value.Length <= MaxLocaleLength
        && char.IsAsciiLetter(value[0])
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static void LogTruncated(ILoggerFactory loggers, Guid tenantId, int shown) =>
        loggers.CreateLogger(typeof(AskEndpoints)).LogWarning(
            "The catalog of tenant {TenantId} is larger than Ask:MaxItems or Ask:MaxCatalogChars; only the first {Shown} items were given to the Ask model.",
            tenantId,
            shown);
}
