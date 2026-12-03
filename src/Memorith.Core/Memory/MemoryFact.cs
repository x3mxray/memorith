using System.Collections.Frozen;
using System.Text.Json;
using Memorith.Core.Tenancy;
using Memorith.Core.Verticals;

namespace Memorith.Core.Memory;

/// <summary>
/// One atomic, typed statement about a guest, with its time range and confidence (architecture §4.1, ADR-0010).
/// The status changes only through the domain methods below, which follow the lifecycle in diagram 16 and
/// throw <see cref="InvalidFactTransitionException"/> for any other transition:
/// <code>
/// Candidate → Validated → Active → Superseded | Expired | Erased
/// Candidate | Validated → Rejected
/// Superseded | Expired → Erased
/// </code>
/// </summary>
public sealed class MemoryFact : ITenantOwned
{
    /// <summary>Size of <see cref="Embedding"/>; the <c>Embedding</c> role always produces vectors of this size.</summary>
    public const int EmbeddingDimensions = 512;

    private static readonly FrozenDictionary<FactStatus, FactStatus[]> Transitions = new Dictionary<FactStatus, FactStatus[]>
    {
        [FactStatus.Candidate] = [FactStatus.Validated, FactStatus.Rejected],
        [FactStatus.Validated] = [FactStatus.Active, FactStatus.Rejected],
        [FactStatus.Active] = [FactStatus.Superseded, FactStatus.Expired, FactStatus.Erased],
        [FactStatus.Superseded] = [FactStatus.Erased],
        [FactStatus.Expired] = [FactStatus.Erased],
        [FactStatus.Erased] = [],
        [FactStatus.Rejected] = [],
    }.ToFrozenDictionary();

    private MemoryFact(
        Guid id,
        Guid tenantId,
        Guid guestId,
        FactType type,
        string subject,
        string predicate,
        string value,
        string text,
        double confidence,
        FactSource source,
        DateTimeOffset createdAt,
        DateTimeOffset? expiresAt)
    {
        Id = id;
        TenantId = tenantId;
        GuestId = guestId;
        Type = type;
        Subject = subject;
        Predicate = predicate;
        Value = value;
        Text = text;
        Confidence = confidence;
        Source = source;
        Status = FactStatus.Candidate;
        CreatedAt = createdAt;
        UpdatedAt = createdAt;
        ExpiresAt = expiresAt;
    }

    public Guid Id { get; private set; }

    public Guid TenantId { get; private set; }

    public Guid GuestId { get; private set; }

    public FactType Type { get; private set; }

    /// <summary>What the fact is about, e.g. <c>brand</c>, <c>shoe_size</c>, <c>material</c>.</summary>
    public string Subject { get; private set; }

    /// <summary>The relation, e.g. <c>prefers</c>, <c>is</c>, <c>avoids</c>.</summary>
    public string Predicate { get; private set; }

    /// <summary>The structured value as a JSON document (stored as <c>jsonb</c>), e.g. <c>"Nike"</c> or <c>{"eu": 43}</c>.</summary>
    public string Value { get; private set; }

    /// <summary>The fact in natural language, e.g. "Prefers Nike running shoes". Embedded for semantic search.</summary>
    public string Text { get; private set; }

    /// <summary>Embedding of <see cref="Text"/> (<see cref="EmbeddingDimensions"/> floats), or null until embedded.</summary>
    public ReadOnlyMemory<float>? Embedding { get; private set; }

    /// <summary>0.0–1.0; raised by repeated evidence, lowered by contradiction.</summary>
    public double Confidence { get; private set; }

    public FactSource Source { get; private set; }

    public FactStatus Status { get; private set; }

    /// <summary>From when the fact holds; set when it becomes active.</summary>
    public DateTimeOffset? ValidFrom { get; private set; }

    /// <summary>Until when the fact held; null while active, set when superseded, expired or erased.</summary>
    public DateTimeOffset? ValidTo { get; private set; }

    /// <summary>When the fact stops holding by itself (intents). The expiry job moves it to <see cref="FactStatus.Expired"/>.</summary>
    public DateTimeOffset? ExpiresAt { get; private set; }

    /// <summary>The fact that replaced this one (set with <see cref="FactStatus.Superseded"/>).</summary>
    public Guid? SupersededBy { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>
    /// Who the fact is about (<c>memory_fact.about</c>, ADR-0015): the guest (default), a companion who travels or
    /// shops with them, or someone else. Set by <c>extraction.v3</c> (T3c.2); the pack's policy decides how the
    /// profile uses facts that are not about the guest.
    /// </summary>
    public FactAbout About { get; private set; } = FactAbout.Self;

    /// <summary>The relation of the person the fact is about (<c>partner</c>, <c>child</c>); null for the guest.</summary>
    public string? AboutRelation { get; private set; }

    /// <summary>Sets who a new fact is about; only while it is still a candidate.</summary>
    public void SetAbout(FactAbout about, string? relation)
    {
        if (Status != FactStatus.Candidate)
        {
            throw new InvalidOperationException("Who a fact is about is set only while it is a candidate.");
        }

        About = about;
        AboutRelation = about == FactAbout.Self || string.IsNullOrWhiteSpace(relation) ? null : relation.Trim().ToLowerInvariant();
    }

    /// <summary>
    /// Creates a fact in the <see cref="FactStatus.Candidate"/> state. <c>value</c> is the structured value as a
    /// JSON document; <c>confidence</c> is 0.0–1.0.
    /// </summary>
    public static MemoryFact CreateCandidate(
        Guid id,
        Guid tenantId,
        Guid guestId,
        FactType type,
        string subject,
        string predicate,
        string value,
        string text,
        double confidence,
        FactSource source,
        DateTimeOffset createdAt,
        DateTimeOffset? expiresAt = null)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("A fact needs an id.", nameof(id));
        }

        if (tenantId == Guid.Empty)
        {
            throw new ArgumentException("A fact needs a tenant.", nameof(tenantId));
        }

        if (guestId == Guid.Empty)
        {
            throw new ArgumentException("A fact needs a guest.", nameof(guestId));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        ArgumentException.ThrowIfNullOrWhiteSpace(predicate);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        EnsureJson(value);
        EnsureConfidence(confidence);

        return new MemoryFact(
            id, tenantId, guestId, type, subject, predicate, value, text, confidence, source, createdAt, expiresAt);
    }

    /// <summary>True when the lifecycle allows going from <paramref name="from"/> to <paramref name="to"/>.</summary>
    public static bool CanTransition(FactStatus from, FactStatus to) =>
        Transitions.TryGetValue(from, out var targets) && targets.Contains(to);

    /// <summary>Candidate → Validated: the candidate passed the policy and confidence guards.</summary>
    public void Validate(DateTimeOffset at) => TransitionTo(FactStatus.Validated, at);

    /// <summary>Candidate or Validated → Rejected: a sensitive category or too low a confidence.</summary>
    public void Reject(DateTimeOffset at) => TransitionTo(FactStatus.Rejected, at);

    /// <summary>Validated → Active (ADD). The fact holds from <paramref name="validFrom"/>.</summary>
    public void Activate(DateTimeOffset validFrom)
    {
        TransitionTo(FactStatus.Active, validFrom);
        ValidFrom = validFrom;
        ValidTo = null;
    }

    /// <summary>
    /// Active → Active with a new confidence (NOOP match in the write cycle: repeat evidence raises it,
    /// contradicting evidence lowers it). Not a status change.
    /// </summary>
    public void Reinforce(double confidence, DateTimeOffset at)
    {
        EnsureStatus(FactStatus.Active, nameof(Reinforce));
        EnsureConfidence(confidence);
        Confidence = confidence;
        UpdatedAt = at;
    }

    /// <summary>Active → Superseded (UPDATE): <paramref name="newFactId"/> replaces this fact from <paramref name="at"/>.</summary>
    public void Supersede(Guid newFactId, DateTimeOffset at)
    {
        if (newFactId == Guid.Empty || newFactId == Id)
        {
            throw new ArgumentException("A fact must be superseded by another fact.", nameof(newFactId));
        }

        TransitionTo(FactStatus.Superseded, at);
        SupersededBy = newFactId;
        ValidTo = at;
    }

    /// <summary>Active → Expired: <see cref="ExpiresAt"/> has passed at <paramref name="at"/>.</summary>
    public void Expire(DateTimeOffset at)
    {
        if (ExpiresAt is not { } expiresAt || expiresAt > at)
        {
            throw new InvalidOperationException(
                $"Fact {Id} is not due to expire at {at:O} (expires_at = {ExpiresAt?.ToString("O") ?? "none"}).");
        }

        TransitionTo(FactStatus.Expired, at);
        ValidTo = at;
    }

    /// <summary>
    /// Active, Superseded or Expired → Erased (DELETE on contradiction, consent withdrawal, GDPR erasure).
    /// The text, value and embedding are cleared at once; erasure jobs then hard-delete the row.
    /// </summary>
    public void Erase(DateTimeOffset at)
    {
        TransitionTo(FactStatus.Erased, at);
        ValidTo ??= at;
        Text = string.Empty;
        Value = "null";
        Embedding = null;
    }

    /// <summary>Sets or replaces the embedding of <see cref="Text"/> (also after an embedding-model change).</summary>
    public void SetEmbedding(ReadOnlyMemory<float> embedding, DateTimeOffset at)
    {
        if (Status is not (FactStatus.Candidate or FactStatus.Validated or FactStatus.Active))
        {
            throw new InvalidFactTransitionException(Id, Status, $"cannot be embedded in status {Status}");
        }

        if (embedding.Length != EmbeddingDimensions)
        {
            throw new ArgumentException(
                $"An embedding must have {EmbeddingDimensions} dimensions, not {embedding.Length}.", nameof(embedding));
        }

        Embedding = embedding;
        UpdatedAt = at;
    }

    /// <summary>
    /// A JSON snapshot of the fact's meaning and lifecycle fields, for <see cref="FactAudit.Before"/> and
    /// <see cref="FactAudit.After"/>. The embedding is not included.
    /// </summary>
    public string ToSnapshotJson()
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("type", SnakeCase(Type));
            writer.WriteString("subject", Subject);
            writer.WriteString("predicate", Predicate);
            writer.WritePropertyName("value");
            using (var value = JsonDocument.Parse(Value))
            {
                value.WriteTo(writer);
            }

            writer.WriteString("text", Text);
            writer.WriteNumber("confidence", Confidence);
            writer.WriteString("source", SnakeCase(Source));
            writer.WriteString("status", SnakeCase(Status));
            WriteNullable(writer, "valid_from", ValidFrom);
            WriteNullable(writer, "valid_to", ValidTo);
            WriteNullable(writer, "expires_at", ExpiresAt);
            if (SupersededBy is { } supersededBy)
            {
                writer.WriteString("superseded_by", supersededBy);
            }
            else
            {
                writer.WriteNull("superseded_by");
            }

            writer.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private void TransitionTo(FactStatus target, DateTimeOffset at)
    {
        if (!CanTransition(Status, target))
        {
            throw new InvalidFactTransitionException(Id, Status, target);
        }

        Status = target;
        UpdatedAt = at;
    }

    private void EnsureStatus(FactStatus expected, string operation)
    {
        if (Status != expected)
        {
            throw new InvalidFactTransitionException(Id, Status, $"cannot {operation} in status {Status}; it must be {expected}");
        }
    }

    private static void EnsureConfidence(double confidence)
    {
        if (double.IsNaN(confidence) || confidence is < 0.0 or > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(confidence), confidence, "Confidence must be between 0.0 and 1.0.");
        }
    }

    private static void EnsureJson(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        try
        {
            using var _ = JsonDocument.Parse(value);
        }
        catch (JsonException ex)
        {
            throw new ArgumentException("The fact value must be a JSON document.", nameof(value), ex);
        }
    }

    private static string SnakeCase<TEnum>(TEnum value)
        where TEnum : struct, Enum =>
        JsonNamingPolicy.SnakeCaseLower.ConvertName(value.ToString());

    private static void WriteNullable(Utf8JsonWriter writer, string name, DateTimeOffset? value)
    {
        if (value is { } v)
        {
            writer.WriteString(name, v);
        }
        else
        {
            writer.WriteNull(name);
        }
    }
}
