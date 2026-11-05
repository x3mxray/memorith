using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Memorith.Core.Guests;
using Memorith.Core.Signals;

namespace Memorith.Api.Events;

/// <summary>What happened. The same names as the Sitecore Cloud SDK events, plus ORDER, CHAT and REVIEW.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<EventKind>))]
public enum EventKind
{
    [JsonStringEnumMemberName("VIEW")]
    View,

    [JsonStringEnumMemberName("ADD")]
    Add,

    [JsonStringEnumMemberName("CHECKOUT")]
    Checkout,

    [JsonStringEnumMemberName("SEARCH")]
    Search,

    [JsonStringEnumMemberName("IDENTITY")]
    Identity,

    [JsonStringEnumMemberName("ORDER")]
    Order,

    /// <summary>An assistant conversation turn; <c>text</c> is required.</summary>
    [JsonStringEnumMemberName("CHAT")]
    Chat,

    /// <summary>A product review; <c>text</c> is required.</summary>
    [JsonStringEnumMemberName("REVIEW")]
    Review,
}

/// <summary>The kind of identifier in <see cref="EventRequest.GuestRef"/>.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<GuestRefKind>))]
public enum GuestRefKind
{
    /// <summary>Sitecore Cloud SDK browser id (the default).</summary>
    [JsonStringEnumMemberName("browser_id")]
    BrowserId,

    [JsonStringEnumMemberName("cdp_guest_ref")]
    CdpGuestRef,

    [JsonStringEnumMemberName("ordercloud_user")]
    OrdercloudUser,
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

    public EventKind? Kind { get; init; }

    /// <summary>The shopper: by default the Cloud SDK browser id. Never an email address (use <see cref="Email"/>).</summary>
    public string? GuestRef { get; init; }

    /// <summary>The kind of <see cref="GuestRef"/>; default <c>browser_id</c>.</summary>
    public GuestRefKind? GuestRefKind { get; init; }

    /// <summary>When the event happened (default: when it was received). At most 5 minutes in the future.</summary>
    public DateTimeOffset? OccurredAt { get; init; }

    /// <summary>The caller's session id, if it has one.</summary>
    public string? SessionId { get; init; }

    /// <summary>Free text: the chat message or review. Required for CHAT and REVIEW. Email addresses in it are redacted.</summary>
    public string? Text { get; init; }

    /// <summary>The shopper's email, e.g. on IDENTITY. Only its SHA-256 hash is stored.</summary>
    public string? Email { get; init; }

    /// <summary>Event details (product id, query, order lines, ...). Email addresses in it are hashed or redacted.</summary>
    [Description("Event details as a JSON object, e.g. {\"productId\":\"sku-1\"}.")]
    public JsonObject? Data { get; init; }

    public EventConsent? Consent { get; init; }

    internal static SignalKind ToSignalKind(EventKind kind) => kind switch
    {
        EventKind.View => SignalKind.View,
        EventKind.Add => SignalKind.Add,
        EventKind.Checkout => SignalKind.Checkout,
        EventKind.Search => SignalKind.Search,
        EventKind.Identity => SignalKind.Identity,
        EventKind.Order => SignalKind.Order,
        EventKind.Chat => SignalKind.Chat,
        EventKind.Review => SignalKind.Review,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown event kind."),
    };

    internal static IdentityKind ToIdentityKind(GuestRefKind? kind) => kind switch
    {
        null or Events.GuestRefKind.BrowserId => IdentityKind.BrowserId,
        Events.GuestRefKind.CdpGuestRef => IdentityKind.CdpGuestRef,
        Events.GuestRefKind.OrdercloudUser => IdentityKind.OrdercloudUser,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown guest reference kind."),
    };
}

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
