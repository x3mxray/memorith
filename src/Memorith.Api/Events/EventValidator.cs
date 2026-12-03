using System.Globalization;
using Memorith.Core.Intake;
using Memorith.Core.Signals;
using Memorith.Core.Verticals;

namespace Memorith.Api.Events;

/// <summary>Request validation for <c>POST /v1/events</c>. Any invalid event rejects the whole request (400).</summary>
internal static class EventValidator
{
    public const int MaxEventIdLength = 256;
    public const int MaxGuestRefLength = 512;
    public const int MaxSessionIdLength = 128;
    public const int MaxTextLength = 16_000;
    public static readonly TimeSpan MaxClockSkew = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Validates <paramref name="batch"/> and resolves each event's kind with the tenant's <paramref name="pack"/>
    /// (<see cref="EventKinds.Resolve"/>); <paramref name="kinds"/> has one entry per event when there are no errors.
    /// </summary>
    public static Dictionary<string, string[]> Validate(
        EventBatch? batch, int maxBatchSize, DateTimeOffset now, VerticalPack pack, out IReadOnlyList<SignalKind> kinds)
    {
        ArgumentNullException.ThrowIfNull(pack);
        kinds = [];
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

        var resolved = new SignalKind[batch.Events.Count];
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

            SignalKind? kind = null;
            if (string.IsNullOrWhiteSpace(e.Kind))
            {
                Add("kind", "Required.");
            }
            else if (EventKinds.Resolve(e.Kind, pack) is { } known)
            {
                kind = known;
                resolved[i] = known;
            }
            else
            {
                var aliases = pack.EventKindAliases.Count == 0 ? string.Empty : $", or an alias: {string.Join(", ", pack.EventKindAliases.Keys.Order(StringComparer.Ordinal))}";
                Add("kind", $"Unknown kind '{Shorten(e.Kind)}'; expected {string.Join(", ", EventKinds.BuiltInNames)}{aliases}.");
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

            if (kind is { } k && EventKinds.IsText(k) && string.IsNullOrWhiteSpace(e.Text))
            {
                Add("text", $"Required for {EventKinds.Name(k)} events.");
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

        if (errors.Count == 0)
        {
            kinds = resolved;
        }

        return errors;
    }

    // The kind is echoed in the error; a long one is cut so the response stays small.
    private static string Shorten(string value) => value.Length <= 64 ? value : value[..64] + "...";
}
