namespace Memorith.Core.Signals;

/// <summary>Stores signals idempotently: a second write with the same tenant and event id is a no-op.</summary>
public interface ISignalWriter
{
    /// <summary>
    /// Inserts <paramref name="signal"/> unless a signal with the same <c>(tenant_id, event_id)</c>
    /// already exists. Joins the caller's open transaction when there is one.
    /// </summary>
    Task<SignalWriteResult> WriteAsync(Signal signal, CancellationToken cancellationToken = default);
}

/// <summary>Outcome of <see cref="ISignalWriter.WriteAsync"/>.</summary>
/// <param name="Inserted">False when the event id was already stored (duplicate delivery).</param>
/// <param name="SignalId">The id of the stored signal: the new one, or the original on a duplicate.</param>
public readonly record struct SignalWriteResult(bool Inserted, Guid SignalId);
