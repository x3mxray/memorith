using Memorith.Core.Messages;
using Memorith.Infrastructure.Persistence;
using Wolverine.EntityFrameworkCore;

namespace Memorith.Infrastructure.Messaging;

/// <summary>
/// <see cref="IMessagePublisher"/> and <see cref="IUnitOfWork"/> on Wolverine's EF Core outbox for the
/// scope's <see cref="MemorithDbContext"/>. Publishing writes the envelope into the context's open
/// transaction (opening one if needed); <see cref="CommitAsync"/> saves, commits and only then hands the
/// messages to their senders. Without a commit the transaction is rolled back with the scope.
/// </summary>
internal sealed class MemorithOutbox(IDbContextOutbox<MemorithDbContext> outbox) : IMessagePublisher, IUnitOfWork
{
    public ValueTask PublishAsync<TMessage>(TMessage message)
        where TMessage : class, IMemorithMessage
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.TenantId == Guid.Empty)
        {
            throw new ArgumentException($"{typeof(TMessage).Name} has no tenant id; every message needs one.", nameof(message));
        }

        var tenantId = outbox.DbContext.CurrentTenantId;
        if (tenantId is { } current && current != message.TenantId)
        {
            throw new InvalidOperationException(
                $"Refusing to publish {typeof(TMessage).Name} for tenant {message.TenantId} from a scope running for tenant {current}.");
        }

        return outbox.PublishAsync(message);
    }

    public Task CommitAsync(CancellationToken cancellationToken = default) =>
        outbox.SaveChangesAndFlushMessagesAsync(cancellationToken);
}
