using Memorith.Core.Tenancy;

namespace Memorith.Infrastructure.Persistence;

/// <summary>
/// Idempotency key for signal intake. <c>signal</c> is partitioned by <c>occurred_at</c>, and Postgres
/// only allows unique indexes on a partitioned table that include the partition key, so
/// <c>(tenant_id, event_id)</c> cannot be unique there. This small non-partitioned table holds that key
/// as its primary key; <see cref="SignalWriter"/> claims it with <c>INSERT ... ON CONFLICT DO NOTHING</c>
/// in the same transaction as the signal insert.
/// </summary>
internal sealed class SignalDedupeEntry : ITenantOwned
{
    public Guid TenantId { get; set; }

    public required string EventId { get; set; }

    public Guid SignalId { get; set; }

    /// <summary>Copied from the signal so retention can drop keys together with old partitions.</summary>
    public DateTimeOffset OccurredAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}
