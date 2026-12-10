using Memorith.Core.Guests;
using Memorith.Core.Signals;

namespace Memorith.Core.Messages;

// Message contracts (architecture §3, "Messages"). They are immutable records that carry ids and the few
// fields a consumer needs to route or skip work; consumers load everything else from the database.
// Keep them backward compatible: add optional members at the end, never rename or remove one.

/// <summary>A signal was stored. Producer: Memory API. Consumer: Ingestion Worker.</summary>
public sealed record SignalReceived(
    Guid TenantId,
    Guid GuestId,
    Guid SignalId,
    SignalKind Kind,
    DateTimeOffset OccurredAt) : IGuestMessage;

/// <summary>
/// The first signal of a new session arrived. Producer: Ingestion Worker.
/// Consumer: Recommendation Builder (warm-up). <see cref="SessionId"/> is Memorith's own session id, never the site's
/// (message bodies outlive an erasure in Wolverine's tables for a while, so they carry ids only).
/// </summary>
public sealed record SessionStarted(
    Guid TenantId,
    Guid GuestId,
    string SessionId,
    DateTimeOffset StartedAt) : IGuestMessage;

/// <summary>
/// A guest's batch of text signals closed and is ready for LLM extraction. Producer: Ingestion Worker.
/// Consumer: Extraction Worker.
/// </summary>
public sealed record ExtractionBatchReady(
    Guid TenantId,
    Guid GuestId,
    Guid BatchId,
    IReadOnlyList<Guid> SignalIds,
    DateTimeOffset ClosedAt) : IGuestMessage;

/// <summary>
/// An identity was linked to <see cref="GuestId"/> (the target guest). When the link merged another guest
/// into the target, <see cref="MergedGuestId"/> is that source guest. Producer: Memory API / Ingestion Worker.
/// Consumer: Ingestion Worker.
/// </summary>
public sealed record IdentityLinked(
    Guid TenantId,
    Guid GuestId,
    Guid IdentityLinkId,
    IdentityKind Kind,
    Guid? MergedGuestId,
    DateTimeOffset LinkedAt) : IGuestMessage;

/// <summary>What changed a guest's memory.</summary>
public enum MemoryChangeSource
{
    /// <summary>Behaviour aggregates computed in code (no LLM).</summary>
    Behaviour,

    /// <summary>The extraction write cycle (facts from text, through the LLM).</summary>
    Extraction,

    /// <summary>An identity merge moved facts between guests.</summary>
    Merge,

    /// <summary>An explicit fact was added or a fact was forgotten through the Memory API.</summary>
    Explicit,

    /// <summary>The fact expiry job moved due facts (typically intents) to Expired.</summary>
    Expiry,
}

/// <summary>
/// A guest's memory changed (facts or behaviour aggregates). Producer: Ingestion and Extraction Workers, the
/// fact expiry job and the Memory API (explicit facts), in the same transaction as the change. Consumers: Recommendation Builder (profile update), CDP Sync Worker.
/// </summary>
public sealed record MemoryChanged(
    Guid TenantId,
    Guid GuestId,
    MemoryChangeSource Source,
    IReadOnlyList<Guid> FactIds,
    DateTimeOffset ChangedAt) : IGuestMessage;

/// <summary>What happened to a product.</summary>
public enum CatalogChangeKind
{
    Upserted,
    Removed,
}

/// <summary>
/// A product was imported, changed or removed. Producer: Catalog Sync Worker. Observability only:
/// it must never fan out to rebuild recommendations (ADR-0011). Partitioned by product.
/// </summary>
public sealed record CatalogChanged(
    Guid TenantId,
    Guid ProductId,
    string Sku,
    CatalogChangeKind Change,
    DateTimeOffset ChangedAt) : IPartitionedMessage
{
    string IPartitionedMessage.PartitionKey => ProductId.ToString("N");
}

/// <summary>
/// A guest was erased (GDPR). Producer: Memory API. Consumers: all workers, each deleting what it owns.
/// </summary>
public sealed record GuestErased(
    Guid TenantId,
    Guid GuestId,
    Guid ErasureRequestId,
    DateTimeOffset ErasedAt) : IGuestMessage;

/// <summary>
/// A guest's stored profile has a deferred embedding (the tenant's AI budget was used up when it was built) that is
/// due to be retried. Producer: the Recommendation Builder's profile embedding timer. Consumer: Recommendation
/// Builder, which rebuilds the profile in the guest's partition, so the retry stays ordered with
/// <see cref="MemoryChanged"/>.
/// </summary>
public sealed record GuestProfileRefreshDue(
    Guid TenantId,
    Guid GuestId,
    DateTimeOffset DueAt) : IGuestMessage;

/// <summary>
/// A guest's CDP sync failed earlier (or CDP didn't know the guest yet) and is due to be retried. Producer: the CDP
/// Sync Worker's retry timer. Consumer: CDP Sync Worker, which syncs again in the guest's partition, so the retry stays
/// ordered with <see cref="MemoryChanged"/>.
/// </summary>
public sealed record CdpSyncDue(
    Guid TenantId,
    Guid GuestId,
    DateTimeOffset DueAt) : IGuestMessage;

/// <summary>
/// An open extraction batch reached a time-based close trigger (session end or max age). Producer: the
/// Ingestion Worker's batch timer. Consumer: Ingestion Worker, which re-checks and closes the batch in the
/// guest's partition, so closing is ordered with the guest's signals.
/// </summary>
public sealed record ExtractionBatchDue(
    Guid TenantId,
    Guid GuestId,
    Guid BatchId,
    DateTimeOffset DueAt) : IGuestMessage;
