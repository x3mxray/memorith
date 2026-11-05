namespace Memorith.Core.Messages;

/// <summary>
/// A message between Memorith processes. Every message belongs to exactly one tenant; handlers run
/// with their scope's tenant set from <see cref="TenantId"/>.
/// </summary>
public interface IMemorithMessage
{
    Guid TenantId { get; }
}

/// <summary>
/// A message that is delivered in order per <see cref="PartitionKey"/>: two messages with the same key
/// are never handled concurrently, and are handled in the order they were published. Messages with
/// different keys are handled in parallel.
/// </summary>
public interface IPartitionedMessage : IMemorithMessage
{
    /// <summary>The ordering key. Not serialized; derived from the message's own fields.</summary>
    string PartitionKey { get; }
}

/// <summary>
/// A message about one guest, partitioned by <see cref="GuestId"/>. This is what keeps the write cycle
/// from ever running concurrently for the same guest (architecture §3).
/// </summary>
public interface IGuestMessage : IPartitionedMessage
{
    Guid GuestId { get; }

    string IPartitionedMessage.PartitionKey => GuestId.ToString("N");
}
