using System.Text.Json;
using Memorith.Core.Memory;
using Memorith.Core.Recommendations;

namespace Memorith.Admin.Guests;

/// <summary>A tenant the explorer can open.</summary>
public sealed record TenantOption(Guid Id, string Name);

/// <summary>The guest header: who the guest is and how they are identified. Shown above every tab.</summary>
public sealed record GuestSummary(
    Guid Id,
    string Status,
    bool IsSynthetic,
    Guid? MergedInto,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastSeenAt,
    IReadOnlyList<IdentityRow> Identities,
    IReadOnlyList<ConsentRow> Consents,
    IReadOnlyList<Guid> MergedFrom,
    int ActiveFacts);

/// <summary>One external identifier of the guest (<c>identity_link</c>); a hashed provider's value is the hash.</summary>
public sealed record IdentityRow(string Kind, string Value, DateTimeOffset CreatedAt);

/// <summary>The guest's recorded consent for one purpose.</summary>
public sealed record ConsentRow(string Purpose, bool Granted, string Source, DateTimeOffset At);

/// <summary>One memory fact as the explorer shows it.</summary>
public sealed record FactRow(
    Guid Id,
    string Type,
    string Subject,
    string Predicate,
    string Value,
    string Text,
    string About,
    string? AboutRelation,
    double Confidence,
    string Source,
    string Status,
    DateTimeOffset? ValidFrom,
    DateTimeOffset? ValidTo,
    DateTimeOffset? ExpiresAt,
    Guid? SupersededBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public static FactRow From(MemoryFact fact)
    {
        ArgumentNullException.ThrowIfNull(fact);
        return new FactRow(
            fact.Id,
            Display.Name(fact.Type),
            fact.Subject,
            fact.Predicate,
            Display.JsonValue(fact.Value),
            fact.Text,
            Display.Name(fact.About),
            fact.AboutRelation,
            fact.Confidence,
            Display.Name(fact.Source),
            Display.Name(fact.Status),
            fact.ValidFrom,
            fact.ValidTo,
            fact.ExpiresAt,
            fact.SupersededBy,
            fact.CreatedAt,
            fact.UpdatedAt);
    }
}

/// <summary>One <c>fact_audit</c> row, with the subject and predicate of its fact.</summary>
public sealed record AuditRow(
    DateTimeOffset At, string Action, string Actor, Guid FactId, string? Subject, string? Predicate, int SignalCount);

/// <summary>
/// One change in the Memory Inspector's feed: a <c>fact_audit</c> row with the fact it changed, as the fact stands now
/// (type, subject, predicate, value and <c>about</c> never change on a fact; an update writes a new fact).
/// </summary>
/// <param name="AuditId">The audit row's id; the feed uses it to skip rows it has already shown.</param>
/// <param name="At">When the change was made.</param>
/// <param name="Action">The audit action, snake_case: <c>add</c>, <c>update</c>, <c>delete</c>, <c>reinforce</c>, <c>expire</c>.</param>
/// <param name="Actor">Who made the change (<c>FactActors</c>).</param>
/// <param name="Fact">The fact the change applies to.</param>
public sealed record InspectorChange(Guid AuditId, DateTimeOffset At, string Action, string Actor, FactRow Fact);

/// <summary>The Timeline tab: facts that no longer hold, and the guest's audit history, newest first.</summary>
public sealed record TimelineView(IReadOnlyList<FactRow> PastFacts, IReadOnlyList<AuditRow> Audit);

/// <summary>One signal behind a fact. <see cref="Content"/> is its text, or its structured data when it has no text.</summary>
public sealed record SignalRow(Guid Id, string Kind, string Source, DateTimeOffset OccurredAt, string? Content);

/// <summary>The Provenance tab, per fact: who decided each change and the signals that were the evidence.</summary>
public sealed record ProvenanceRow(FactRow Fact, IReadOnlyList<string> Actors, IReadOnlyList<SignalRow> Signals);

/// <summary>One behaviour aggregate: the score as stored at <see cref="UpdatedAt"/> (it decays from there).</summary>
public sealed record AggregateRow(string Dimension, string Key, double Score, DateTimeOffset UpdatedAt);

/// <summary>The Profile filters tab: the stored <c>guest_profile</c> and how its embedding stands.</summary>
public sealed record ProfileView(GuestProfile Profile, string? EmbeddingModel, DateTimeOffset? EmbeddingDueAt, DateTimeOffset UpdatedAt);

/// <summary>The CDP traits tab: the last snapshot synced to CDP and the sync state.</summary>
public sealed record CdpView(
    string Status,
    DateTimeOffset? SyncedAt,
    string Sinks,
    IReadOnlyList<KeyValuePair<string, string>> Traits,
    int Attempts,
    string? LastError,
    DateTimeOffset? RetryAt);

/// <summary>Formatting shared by the explorer pages.</summary>
public static class Display
{
    /// <summary>An enum value as stored and sent on the wire: snake_case (<c>life_event</c>).</summary>
    public static string Name<TEnum>(TEnum value)
        where TEnum : struct, Enum =>
        JsonNamingPolicy.SnakeCaseLower.ConvertName(value.ToString());

    /// <summary>A stored JSON value for display: a JSON string without its quotes, anything else as compact JSON.</summary>
    public static string JsonValue(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return string.Empty;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.String
                ? document.RootElement.GetString() ?? string.Empty
                : document.RootElement.GetRawText();
        }
        catch (JsonException)
        {
            return json;
        }
    }

    /// <summary>A timestamp in UTC, to the second (<c>2026-12-10 14:03:05Z</c>); empty for null.</summary>
    public static string Time(DateTimeOffset? at) =>
        at?.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;

    public static string Number(double value) => value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
}
