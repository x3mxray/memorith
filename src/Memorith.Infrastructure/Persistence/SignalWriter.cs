using Memorith.Core.Signals;
using Memorith.Core.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace Memorith.Infrastructure.Persistence;

/// <summary>
/// Idempotent signal insert. In one transaction it claims <c>(tenant_id, event_id)</c> in
/// <c>signal_dedupe</c> with <c>INSERT ... ON CONFLICT DO NOTHING</c> and inserts the signal only if the
/// claim succeeded. A concurrent writer with the same key blocks on the primary key until the first
/// transaction ends, then sees the conflict, so exactly one row is ever stored.
/// </summary>
internal sealed class SignalWriter(MemorithDbContext db, ITenantContext tenantContext) : ISignalWriter
{
    public async Task<SignalWriteResult> WriteAsync(Signal signal, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(signal);

        if (tenantContext.TenantId is { } current && current != signal.TenantId)
        {
            throw new InvalidOperationException(
                $"Refusing to write a signal for tenant {signal.TenantId} from a scope running for tenant {current}.");
        }

        if (db.Database.CurrentTransaction is not null)
        {
            // Join the caller's transaction (e.g. a Wolverine outbox); the caller commits.
            return await WriteCoreAsync(signal, cancellationToken).ConfigureAwait(false);
        }

        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(
            (Writer: this, Signal: signal),
            static async (context, state, ct) =>
            {
                var transaction = await context.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                await using var _ = transaction.ConfigureAwait(false);
                var result = await state.Writer.WriteCoreAsync(state.Signal, ct).ConfigureAwait(false);
                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return result;
            },
            verifySucceeded: null,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<SignalWriteResult> WriteCoreAsync(Signal signal, CancellationToken cancellationToken)
    {
        var claimed = await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO signal_dedupe (tenant_id, event_id, signal_id, occurred_at)
            VALUES ({signal.TenantId}, {signal.EventId}, {signal.Id}, {signal.OccurredAt})
            ON CONFLICT (tenant_id, event_id) DO NOTHING
            """,
            cancellationToken).ConfigureAwait(false);

        if (claimed == 0)
        {
            var existingId = await db.SignalDedupe
                .IgnoreQueryFilters([MemorithDbContext.TenantFilter])
                .Where(d => d.TenantId == signal.TenantId && d.EventId == signal.EventId)
                .Select(d => d.SignalId)
                .SingleAsync(cancellationToken).ConfigureAwait(false);
            return new SignalWriteResult(Inserted: false, existingId);
        }

        db.Signals.Add(signal);
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Do not leave the signal tracked if the transaction is retried or rolled back.
            db.Entry(signal).State = EntityState.Detached;
            throw;
        }

        return new SignalWriteResult(Inserted: true, signal.Id);
    }
}
