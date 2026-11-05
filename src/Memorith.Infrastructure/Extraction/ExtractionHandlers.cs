using Memorith.Core.Messages;
using Memorith.Infrastructure.Persistence;
using Wolverine;

namespace Memorith.Infrastructure.Extraction;

// The Wolverine handler of the Extraction role, registered by AddMemorithExtraction in Memorith.Workers only.
// It takes MemorithDbContext as a parameter, so Wolverine wraps it in one transaction on that context
// (AutoApplyTransactions) and stores the returned messages in the same transaction (EF Core outbox): the fact
// changes, fact_audit rows, signal states and MemoryChanged commit together. Messages are partitioned by guest id,
// so a guest's batches are extracted one at a time. Not named "*Handler" (see IngestionHandlers.cs).

/// <summary>Handles <see cref="ExtractionBatchReady"/> (Extraction role): extraction and the write cycle.</summary>
public static class ExtractionBatchReadyExtraction
{
    public static async Task<OutgoingMessages> HandleAsync(
        ExtractionBatchReady message, MemorithDbContext db, ExtractionProcessor processor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(processor);
        var outgoing = new OutgoingMessages();
        outgoing.AddRange(await processor.HandleAsync(message, db, cancellationToken).ConfigureAwait(false));
        return outgoing;
    }
}
