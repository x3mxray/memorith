using Memorith.Core.Messages;
using Memorith.Infrastructure.Persistence;
using Wolverine;

namespace Memorith.Infrastructure.Ingestion;

// Wolverine handlers of the Ingestion role, registered by AddMemorithIngestion in Memorith.Workers only.
// Each takes MemorithDbContext as a parameter, so Wolverine wraps it in a transaction on that context
// (AutoApplyTransactions) and stores the returned messages in the same transaction (EF Core outbox).
// Messages are partitioned by guest id: a guest's messages run one at a time, in order.
// The class names deliberately do not end in "Handler": Wolverine's conventional discovery would otherwise
// pick them up in the API too (which must not handle messages, and whose retrying EF Core strategy makes
// Wolverine refuse to start with a transactional handler). They are included explicitly instead.

/// <summary>Handles <see cref="SignalReceived"/> (Ingestion role).</summary>
public static class SignalReceivedIngestion
{
    public static async Task<OutgoingMessages> HandleAsync(
        SignalReceived message, MemorithDbContext db, IngestionProcessor processor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(processor);
        return ToOutgoing(await processor.HandleSignalAsync(message, db, cancellationToken).ConfigureAwait(false));
    }

    internal static OutgoingMessages ToOutgoing(IReadOnlyList<object> messages)
    {
        var outgoing = new OutgoingMessages();
        outgoing.AddRange(messages);
        return outgoing;
    }
}

/// <summary>Handles <see cref="IdentityLinked"/> (Ingestion role): the guest merge, facts and consent included.</summary>
public static class IdentityLinkedIngestion
{
    public static async Task<OutgoingMessages> HandleAsync(
        IdentityLinked message, MemorithDbContext db, IngestionProcessor processor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(processor);
        return SignalReceivedIngestion.ToOutgoing(await processor.HandleIdentityLinkedAsync(message, db, cancellationToken).ConfigureAwait(false));
    }
}

/// <summary>Handles <see cref="ExtractionBatchDue"/> (Ingestion role): time-based batch closing.</summary>
public static class ExtractionBatchDueIngestion
{
    public static async Task<OutgoingMessages> HandleAsync(
        ExtractionBatchDue message, MemorithDbContext db, IngestionProcessor processor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(processor);
        return SignalReceivedIngestion.ToOutgoing(await processor.HandleBatchDueAsync(message, db, cancellationToken).ConfigureAwait(false));
    }
}
