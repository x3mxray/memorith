namespace Memorith.Infrastructure.Messaging;

/// <summary>The message transport, chosen by <c>Messaging:Transport</c>.</summary>
public enum MessagingTransport
{
    /// <summary>Wolverine's PostgreSQL transport on the Memorith database (default; no extra infrastructure).</summary>
    Postgres,

    RabbitMq,

    AzureServiceBus,

    Kafka,
}

/// <summary>What a process does with messages.</summary>
public enum MessagingRole
{
    /// <summary>
    /// Publishes and handles messages (<c>Memorith.Workers</c>). Takes part in the exclusive, cluster-wide
    /// assignment of the partition queues.
    /// </summary>
    Processor,

    /// <summary>
    /// Only publishes (<c>Memorith.Api</c>). Writes to the partition queues through the outbox but never
    /// listens to them, so no handler ever runs in this process.
    /// </summary>
    PublishOnly,
}

/// <summary>The <c>Messaging</c> configuration section.</summary>
public sealed class MessagingOptions
{
    public const string SectionName = "Messaging";

    /// <summary>Schema for Wolverine's own tables (inbox, outbox, nodes, queues). Wolverine creates it at startup.</summary>
    public const string Schema = "wolverine";

    /// <summary>Base name of the partition queues: <c>memorith_partition1</c> … <c>memorith_partitionN</c>.</summary>
    public const string PartitionQueueBaseName = "memorith_partition";

    public MessagingTransport Transport { get; set; } = MessagingTransport.Postgres;

    /// <summary>
    /// Number of partition queues. Each queue is consumed by exactly one process at a time; inside it,
    /// messages with the same partition key run one after another. Must be the same in every process.
    /// </summary>
    public int Partitions { get; set; } = 4;
}
