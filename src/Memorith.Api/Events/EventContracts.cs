using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Memorith.Core.Guests;
using Memorith.Core.Signals;

namespace Memorith.Api.Events;

/// <summary>
/// One identity of the visitor, in the shape of the Cloud SDK IDENTITY event's <c>identifiers</c>: the provider is
/// one the tenant configures (<c>Identity:Providers</c>, ADR-0019), such as <c>email</c> or <c>membershipId</c>.
/// </summary>
public sealed record EventIdentifier
{
    /// <summary>The identity provider's name.</summary>
    public string? Provider { get; init; }

    /// <summary>The visitor's id with that provider. A hashed provider's id (email) is stored only as its SHA-256.</summary>
    public string? Id { get; init; }
}

/// <summary>Consent state the caller read from its consent management platform.</summary>
public sealed record EventConsent
{
    /// <summary>Consent to personalization. Events without it are dropped at intake.</summary>
    public bool? Personalization { get; init; }
}

/// <summary>One event. Idempotent by <see cref="EventId"/> within the caller's tenant.</summary>
public sealed record EventRequest
{
    /// <summary>Caller-chosen idempotency key, unique per tenant (at most 256 characters). A repeat is accepted and ignored.</summary>
    public string? EventId { get; init; }

    /// <summary>
    /// What happened: <c>VIEW</c>, <c>ADD</c>, <c>CHECKOUT</c>, <c>SEARCH</c>, <c>IDENTITY</c>, <c>ORDER</c>, <c>CHAT</c>
    /// (an assistant conversation turn) or <c>REVIEW</c> (both need <c>text</c>); the same names as the Sitecore
    /// Cloud SDK events, ignoring case. The tenant's vertical pack may add aliases (travel: <c>BOOKING</c> and
    /// <c>ORDER_CHECKOUT</c> are ORDER, <c>CONFIRM</c> is CHECKOUT). Any other kind rejects the request.
    /// </summary>
    public string? Kind { get; init; }

    /// <summary>The shopper: by default the Cloud SDK browser id. Never an email address (use <see cref="Email"/>).</summary>
    public string? GuestRef { get; init; }

    /// <summary>
    /// The kind of <see cref="GuestRef"/>: <c>browser_id</c> (default), <c>cdp_guest_ref</c>, or one of the tenant's
    /// identity providers.
    /// </summary>
    public string? GuestRefKind { get; init; }

    /// <summary>When the event happened (default: when it was received). At most 5 minutes in the future.</summary>
    public DateTimeOffset? OccurredAt { get; init; }

    /// <summary>The caller's session id, if it has one.</summary>
    public string? SessionId { get; init; }

    /// <summary>Free text: the chat message or review. Required for CHAT and REVIEW (and aliases of them). Email addresses in it are redacted.</summary>
    public string? Text { get; init; }

    /// <summary>The shopper's email, e.g. on IDENTITY: shorthand for the identifier <c>{ provider: "email", id }</c>. Only its SHA-256 hash is stored.</summary>
    public string? Email { get; init; }

    /// <summary>
    /// The visitor's identities, usually on IDENTITY (a login): each links the guest to a configured identity
    /// provider, and an identity another guest already holds merges the two guests.
    /// </summary>
    public IReadOnlyList<EventIdentifier>? Identifiers { get; init; }

    /// <summary>Event details (product id, query, order lines, ...). Email addresses in it are hashed or redacted.</summary>
    [Description("Event details as a JSON object, e.g. {\"productId\":\"sku-1\"}.")]
    public JsonObject? Data { get; init; }

    public EventConsent? Consent { get; init; }
}

/// <summary>An event after validation: its signal kind, guest reference and identities, resolved for the tenant.</summary>
/// <param name="Kind">The signal kind (pack aliases applied).</param>
/// <param name="GuestRefKind">The kind of the guest reference.</param>
/// <param name="GuestRef">The guest reference in its stored form (hashed for a hashed provider).</param>
/// <param name="Identities">The identities the event carries, in their stored form.</param>
internal sealed record ResolvedEvent(
    SignalKind Kind,
    IdentityKind GuestRefKind,
    string GuestRef,
    IReadOnlyList<(IdentityKind Kind, string Value)> Identities);

/// <summary>
/// The body of <c>POST /v1/events</c>: one event object, or an array of events.
/// </summary>
[JsonConverter(typeof(EventBatchJsonConverter))]
public sealed class EventBatch
{
    public EventBatch(IReadOnlyList<EventRequest> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        Events = events;
    }

    public IReadOnlyList<EventRequest> Events { get; }
}

/// <summary>Reads <see cref="EventBatch"/> from either a single event object or an array of them.</summary>
internal sealed class EventBatchJsonConverter : JsonConverter<EventBatch>
{
    public override EventBatch Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType switch
        {
            JsonTokenType.StartArray => new EventBatch(
                JsonSerializer.Deserialize<List<EventRequest?>>(ref reader, options)?
                    .Select(e => e ?? throw new JsonException("An event must be an object, not null."))
                    .ToList()
                ?? []),
            JsonTokenType.StartObject => new EventBatch(
                [JsonSerializer.Deserialize<EventRequest>(ref reader, options) ?? throw new JsonException("The event is empty.")]),
            _ => throw new JsonException("The body must be an event object or an array of event objects."),
        };

    public override void Write(Utf8JsonWriter writer, EventBatch value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(value);
        JsonSerializer.Serialize(writer, value.Events, options);
    }
}

/// <summary>What happened to one event.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<EventOutcome>))]
public enum EventOutcome
{
    /// <summary>Stored and published for processing.</summary>
    [JsonStringEnumMemberName("accepted")]
    Accepted,

    /// <summary>An event with this id was already stored; nothing changed.</summary>
    [JsonStringEnumMemberName("duplicate")]
    Duplicate,

    /// <summary>Not stored, see <see cref="EventResult.Reason"/> (e.g. no consent).</summary>
    [JsonStringEnumMemberName("dropped")]
    Dropped,
}

/// <param name="EventId">The event's id.</param>
/// <param name="Outcome">What happened to it.</param>
/// <param name="Reason">Why it was dropped: <c>no_consent</c> or <c>guest_erased</c>.</param>
public sealed record EventResult(string EventId, EventOutcome Outcome, string? Reason = null);

/// <summary>The 202 response of <c>POST /v1/events</c>, in request order.</summary>
public sealed record EventsAcceptedResponse(int Accepted, int Duplicates, int Dropped, IReadOnlyList<EventResult> Results);
