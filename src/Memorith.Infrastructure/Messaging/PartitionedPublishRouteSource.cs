using JasperFx.Core;
using Memorith.Core.Messages;
using Wolverine;
using Wolverine.Runtime;
using Wolverine.Runtime.Routing;
using Wolverine.Transports.Sending;

namespace Memorith.Infrastructure.Messaging;

/// <summary>
/// Routing for <see cref="MessagingRole.PublishOnly"/> processes. Wolverine's global partitioning
/// (<c>UseShardedPostgresqlQueues</c>) always makes the process a listener for the partition queues too,
/// so a publisher would be assigned partitions and receive messages it has no handlers for. This route
/// source sends every <see cref="IPartitionedMessage"/> straight to its partition queue instead, choosing
/// the queue with the same deterministic hash Wolverine's sharded routes use, so the processor that owns
/// the queue sees it in the same partition as messages published by the workers themselves.
/// </summary>
internal sealed class PartitionedPublishRouteSource(string queueBaseName, int partitions) : IMessageRouteSource
{
    public bool IsAdditive => false;

    public IEnumerable<IMessageRoute> FindRoutes(Type messageType, IWolverineRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(messageType);
        ArgumentNullException.ThrowIfNull(runtime);

        if (!typeof(IPartitionedMessage).IsAssignableFrom(messageType))
        {
            return [];
        }

        var slots = new IMessageRoute[partitions];
        for (var i = 0; i < partitions; i++)
        {
            var uri = new Uri($"postgresql://{queueBaseName}{i + 1}");
            runtime.Endpoints.GetOrBuildSendingAgent(uri);
            var endpoint = runtime.Endpoints.EndpointFor(uri)
                ?? throw new InvalidOperationException($"The PostgreSQL queue {uri} could not be created.");
            slots[i] = MessageRoute.For(messageType, endpoint, runtime);
        }

        return [new PartitionedPublishRoute(queueBaseName, slots)];
    }

    /// <summary>The partition (0-based) for a key. Same function as Wolverine's sharded routing.</summary>
    internal static int SlotFor(string partitionKey, int partitions) =>
        Math.Abs(partitionKey.GetDeterministicHashCode() % partitions);

    private sealed class PartitionedPublishRoute(string queueBaseName, IMessageRoute[] slots) : IMessageRoute
    {
        public Envelope CreateForSending(object message, DeliveryOptions? options, ISendingAgent localDurableQueue, WolverineRuntime runtime, string? topicName)
        {
            var partitionKey = options?.GroupId is { Length: > 0 } explicitGroup
                ? explicitGroup
                : ((IPartitionedMessage)message).PartitionKey;

            var envelope = slots[SlotFor(partitionKey, slots.Length)]
                .CreateForSending(message, options, localDurableQueue, runtime, topicName);
            envelope.GroupId = partitionKey;
            return envelope;
        }

        public MessageSubscriptionDescriptor Describe() => new()
        {
            Description = "Partitioned (publish only)",
            Endpoint = new Uri($"shard://postgresql/{queueBaseName}"),
            Partitions = slots.Select(s => s.Describe()).ToArray(),
        };
    }
}
