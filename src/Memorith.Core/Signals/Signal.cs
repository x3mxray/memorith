using Memorith.Core.Tenancy;

namespace Memorith.Core.Signals;

/// <summary>What happened. Behaviour kinds feed aggregates in code; text kinds go to LLM extraction.</summary>
public enum SignalKind
{
    View,
    Add,
    Checkout,
    Search,
    Identity,
    Order,
    Chat,
    Review,
    SupportNote,
}

/// <summary>Where a signal is in the extraction pipeline.</summary>
public enum ExtractionState
{
    /// <summary>Behaviour signal: never sent to an LLM.</summary>
    NotApplicable,

    /// <summary>Text signal waiting for its guest's batch to close.</summary>
    Pending,

    /// <summary>Text kept for <c>OnReturn</c> extraction mode; extracted only if the guest returns, identifies or buys.</summary>
    Deferred,

    Extracted,

    /// <summary>Pre-filter decided there was nothing worth remembering.</summary>
    Skipped,
}

public static class SignalKindExtensions
{
    /// <summary>True for kinds that carry free text (chat, review, support note) and may produce facts.</summary>
    public static bool IsText(this SignalKind kind) =>
        kind is SignalKind.Chat or SignalKind.Review or SignalKind.SupportNote;
}

/// <summary>
/// One received event about a guest. Stored in the month-partitioned <c>signal</c> table;
/// <see cref="EventId"/> is unique per tenant, which makes intake idempotent.
/// </summary>
public sealed class Signal : ITenantOwned
{
    public Signal(
        Guid id,
        Guid tenantId,
        Guid guestId,
        SignalKind kind,
        string eventId,
        string source,
        string payload,
        DateTimeOffset occurredAt,
        DateTimeOffset receivedAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventId);
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(payload);

        Id = id;
        TenantId = tenantId;
        GuestId = guestId;
        Kind = kind;
        EventId = eventId;
        Source = source;
        Payload = payload;
        OccurredAt = occurredAt;
        ReceivedAt = receivedAt;
        ExtractionState = kind.IsText() ? ExtractionState.Pending : ExtractionState.NotApplicable;
    }

    public Guid Id { get; private set; }

    public Guid TenantId { get; private set; }

    public Guid GuestId { get; private set; }

    public SignalKind Kind { get; private set; }

    /// <summary>Caller-supplied idempotency key, unique per tenant.</summary>
    public string EventId { get; private set; }

    /// <summary>Intake channel, e.g. <c>api</c>, <c>ordercloud</c>, <c>cdp_export</c>.</summary>
    public string Source { get; private set; }

    /// <summary>Event body as a JSON document (stored as <c>jsonb</c>).</summary>
    public string Payload { get; private set; }

    /// <summary>When the event happened; also the partition key.</summary>
    public DateTimeOffset OccurredAt { get; private set; }

    public DateTimeOffset ReceivedAt { get; private set; }

    public DateTimeOffset? ProcessedAt { get; private set; }

    public ExtractionState ExtractionState { get; private set; }

    public void MarkProcessed(DateTimeOffset at) => ProcessedAt = at;

    public void SetExtractionState(ExtractionState state)
    {
        if (!Kind.IsText() && state != ExtractionState.NotApplicable)
        {
            throw new InvalidOperationException($"Behaviour signal kind {Kind} never goes through extraction.");
        }

        ExtractionState = state;
    }
}
