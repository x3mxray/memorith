using System.Globalization;
using Memorith.Core.Intake;

namespace Memorith.Api.Events;

/// <summary>Request validation for <c>POST /v1/events</c>. Any invalid event rejects the whole request (400).</summary>
internal static class EventValidator
{
    public const int MaxEventIdLength = 256;
    public const int MaxGuestRefLength = 512;
    public const int MaxSessionIdLength = 128;
    public const int MaxTextLength = 16_000;
    public static readonly TimeSpan MaxClockSkew = TimeSpan.FromMinutes(5);

    public static Dictionary<string, string[]> Validate(EventBatch? batch, int maxBatchSize, DateTimeOffset now)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (batch is null || batch.Events.Count == 0)
        {
            errors["events"] = ["The body must contain at least one event."];
            return errors;
        }

        if (batch.Events.Count > maxBatchSize)
        {
            errors["events"] = [string.Create(CultureInfo.InvariantCulture, $"At most {maxBatchSize} events per request.")];
            return errors;
        }

        for (var i = 0; i < batch.Events.Count; i++)
        {
            var e = batch.Events[i];
            var at = string.Create(CultureInfo.InvariantCulture, $"events[{i}]");
            void Add(string field, string message) => errors[$"{at}.{field}"] = [message];

            if (string.IsNullOrWhiteSpace(e.EventId))
            {
                Add("eventId", "Required.");
            }
            else if (e.EventId.Length > MaxEventIdLength)
            {
                Add("eventId", $"At most {MaxEventIdLength} characters.");
            }

            if (e.Kind is null)
            {
                Add("kind", "Required.");
            }

            if (string.IsNullOrWhiteSpace(e.GuestRef))
            {
                Add("guestRef", "Required.");
            }
            else if (e.GuestRef.Length > MaxGuestRefLength)
            {
                Add("guestRef", $"At most {MaxGuestRefLength} characters.");
            }
            else if (!string.Equals(EmailScrubber.RedactText(e.GuestRef), e.GuestRef, StringComparison.Ordinal))
            {
                Add("guestRef", "Must not be an email address; send the email in 'email' instead (only its hash is stored).");
            }

            if (e.Kind is EventKind.Chat or EventKind.Review && string.IsNullOrWhiteSpace(e.Text))
            {
                Add("text", "Required for CHAT and REVIEW events.");
            }
            else if (e.Text is { Length: > MaxTextLength })
            {
                Add("text", $"At most {MaxTextLength} characters.");
            }

            if (e.SessionId is { Length: > MaxSessionIdLength })
            {
                Add("sessionId", $"At most {MaxSessionIdLength} characters.");
            }

            if (e.Email is { } email && (string.IsNullOrWhiteSpace(email) || !email.Contains('@', StringComparison.Ordinal)))
            {
                Add("email", "Not an email address.");
            }

            if (e.OccurredAt is { } occurredAt && occurredAt > now + MaxClockSkew)
            {
                Add("occurredAt", "Must not be in the future.");
            }
        }

        return errors;
    }
}
