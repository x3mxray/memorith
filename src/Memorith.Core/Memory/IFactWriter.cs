namespace Memorith.Core.Memory;

/// <summary>
/// A fact stated explicitly by or for the shopper ("remember my size is 43"), as given to
/// <see cref="IFactWriter.AddExplicitAsync"/>. <see cref="Value"/> is a JSON document.
/// </summary>
public sealed record ExplicitFact(
    FactType Type,
    string Subject,
    string Predicate,
    string Value,
    string Text,
    double Confidence,
    DateTimeOffset? ExpiresAt);

/// <summary>What a <see cref="IFactWriter"/> call did.</summary>
public enum FactWriteOutcome
{
    /// <summary>A new active fact was stored.</summary>
    Added,

    /// <summary>
    /// An equal active fact (same subject, predicate and value) already exists; no new fact was stored (the
    /// existing one is reinforced when the new confidence is higher).
    /// </summary>
    Unchanged,

    /// <summary>The fact was moved to <see cref="FactStatus.Erased"/>.</summary>
    Erased,

    /// <summary>The fact was already erased; nothing was written.</summary>
    AlreadyErased,

    /// <summary>The guest (or the fact, for that guest) does not exist in the tenant, or the guest is being erased.</summary>
    NotFound,

    /// <summary>The fact's status does not allow erasure (candidate, validated or rejected facts are never served).</summary>
    NotErasable,
}

/// <param name="Outcome">What happened.</param>
/// <param name="Fact">The fact written or found (the existing one for <see cref="FactWriteOutcome.Unchanged"/>); null when not found.</param>
public sealed record FactWriteResult(FactWriteOutcome Outcome, MemoryFact? Fact);

/// <summary>
/// Writes fact changes for one guest. Every change is one transaction holding the fact change, its
/// <see cref="FactAudit"/> row and a <c>MemoryChanged</c> outbox message, under a lock on the guest row so it
/// never interleaves with another write for the same guest.
/// </summary>
/// <remarks>
/// Explicit adds go through the same ADD / UPDATE / DELETE / no-change rules (<see cref="FactDecisionRules"/>) as
/// the extraction write cycle, under the same guest lock.
/// </remarks>
public interface IFactWriter
{
    /// <summary>
    /// Adds an explicit fact (<see cref="FactSource.Explicit"/>), embedded through the <c>Embedding</c> role.
    /// An equal active fact makes this a no-op (<see cref="FactWriteOutcome.Unchanged"/>); a new value of a
    /// single-valued attribute (<c>is</c>) supersedes the old fact; an opposite statement (<c>prefers</c> vs
    /// <c>avoids</c> the same value) erases it. Both return <see cref="FactWriteOutcome.Added"/> with the new fact.
    /// </summary>
    Task<FactWriteResult> AddExplicitAsync(Guid tenantId, Guid guestId, ExplicitFact fact, string actor, CancellationToken cancellationToken = default);

    /// <summary>
    /// Forgets a fact: moves it to <see cref="FactStatus.Erased"/> (text, value and embedding cleared) and clears
    /// the payloads of its earlier audit rows, so the forgotten content is not kept anywhere.
    /// </summary>
    Task<FactWriteResult> EraseAsync(Guid tenantId, Guid guestId, Guid factId, string actor, CancellationToken cancellationToken = default);
}
