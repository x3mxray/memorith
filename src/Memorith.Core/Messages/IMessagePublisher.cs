namespace Memorith.Core.Messages;

/// <summary>
/// Publishes messages through the transactional outbox of the current scope. A published message is
/// stored in the same database transaction as the scope's other changes and is delivered only after
/// <see cref="IUnitOfWork.CommitAsync"/> commits it. If the scope ends without a commit, or the
/// transaction rolls back, the message is never delivered.
/// </summary>
/// <remarks>
/// For code outside message handlers (API endpoints, jobs). Inside a message handler, return the
/// outgoing messages from the handler (cascading messages) so they join the handler's own transaction.
/// </remarks>
public interface IMessagePublisher
{
    ValueTask PublishAsync<TMessage>(TMessage message)
        where TMessage : class, IMemorithMessage;
}

/// <summary>The scope's unit of work: database changes plus the outbox messages published with them.</summary>
public interface IUnitOfWork
{
    /// <summary>
    /// Saves pending changes, commits the open transaction (one is opened by the first publish if needed)
    /// and then releases the published messages for delivery.
    /// </summary>
    Task CommitAsync(CancellationToken cancellationToken = default);
}
