using JasperFx;
using Memorith.Core.Messages;
using Memorith.Core.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Wolverine;
using Wolverine.EntityFrameworkCore;
using Wolverine.ErrorHandling;
using Wolverine.Postgresql;

namespace Memorith.Infrastructure.Messaging;

/// <summary>Names to subscribe to in OpenTelemetry (Wolverine emits a span and metrics per handled message).</summary>
public static class MessagingTelemetry
{
    public const string ActivitySourceName = "Wolverine";

    /// <summary>Wolverine's meter is <c>Wolverine:{ServiceName}</c>; subscribe with this wildcard.</summary>
    public const string MeterNamePattern = "Wolverine:*";
}

public static class MessagingExtensions
{
    /// <summary>
    /// Registers Wolverine messaging (ADR-0007) from the <c>Messaging</c> section, on the
    /// <c>ConnectionStrings:{connectionStringName}</c> database. Call after <c>AddMemorithPersistence</c>.
    /// </summary>
    /// <param name="builder">The host builder.</param>
    /// <param name="role">
    /// <see cref="MessagingRole.Processor"/> for workers; <see cref="MessagingRole.PublishOnly"/> for the API.
    /// </param>
    /// <param name="configure">Extra Wolverine configuration (handler discovery, tests).</param>
    /// <param name="connectionStringName">Name of the Memorith database connection string.</param>
    public static TBuilder AddMemorithMessaging<TBuilder>(
        this TBuilder builder,
        MessagingRole role,
        Action<WolverineOptions>? configure = null,
        string connectionStringName = "memorith")
        where TBuilder : IHostApplicationBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionStringName);

        var connectionString = builder.Configuration.GetConnectionString(connectionStringName)
            ?? throw new InvalidOperationException(
                $"Connection string '{connectionStringName}' is missing. Run through the AppHost or set ConnectionStrings__{connectionStringName}.");
        builder.Services.AddMemorithMessaging(builder.Configuration, connectionString, role, configure);
        return builder;
    }

    /// <summary>Registers Wolverine messaging with an explicit connection string (tests, tools).</summary>
    public static IServiceCollection AddMemorithMessaging(
        this IServiceCollection services,
        IConfiguration configuration,
        string connectionString,
        MessagingRole role,
        Action<WolverineOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        var options = configuration.GetSection(MessagingOptions.SectionName).Get<MessagingOptions>() ?? new MessagingOptions();
        Validate(options);

        services.AddSingleton(options);
        services.TryAddScoped<MemorithOutbox>();
        services.TryAddScoped<IMessagePublisher>(sp => sp.GetRequiredService<MemorithOutbox>());
        services.TryAddScoped<IUnitOfWork>(sp => sp.GetRequiredService<MemorithOutbox>());

        services.AddWolverine(ExtensionDiscovery.ManualOnly, opts =>
        {
            ConfigurePostgres(opts, options, connectionString, role);

            // Handler pipelines are generated and compiled with Roslyn at startup (TypeLoadMode.Dynamic).
            opts.UseRuntimeCompilation();

            // Outbox on MemorithDbContext: envelopes are written inside its transaction (raw SQL into the
            // wolverine schema, so the EF model and migrations are untouched) and sent only after commit.
            opts.UseEntityFrameworkCoreTransactions();
            opts.Policies.AutoApplyTransactions();
            opts.Policies.UseDurableLocalQueues();

            // Handlers run with the message's tenant. ITenantContext is a factory registration over the scoped
            // TenantContext, so always resolve it from the message scope rather than constructing it inline.
            opts.CodeGeneration.AlwaysUseServiceLocationFor<ITenantContext>();
            opts.Policies.ForMessagesOfType<IMemorithMessage>().AddMiddleware(typeof(TenantContextMiddleware));

            configure?.Invoke(opts);
        });

        return services;
    }

    /// <summary>Checks the configuration up front, so a bad setting fails at registration, not mid-startup.</summary>
    internal static void Validate(MessagingOptions options)
    {
        switch (options.Transport)
        {
            case MessagingTransport.Postgres:
                break;
            case MessagingTransport.RabbitMq:
            case MessagingTransport.AzureServiceBus:
            case MessagingTransport.Kafka:
                throw new NotSupportedException(
                    $"{MessagingOptions.SectionName}:Transport = {options.Transport} is not implemented yet; only 'postgres' is. " +
                    "Broker transports arrive with task T5.4 (docs/implementation/agent-plan.md).");
            default:
                throw new NotSupportedException($"Unknown {MessagingOptions.SectionName}:Transport '{options.Transport}'.");
        }

        if (options.Partitions < 1)
        {
            throw new InvalidOperationException($"{MessagingOptions.SectionName}:Partitions must be at least 1 (was {options.Partitions}).");
        }
    }

    private static void ConfigurePostgres(WolverineOptions opts, MessagingOptions options, string connectionString, MessagingRole role)
    {
        // Durable inbox/outbox, node registry and the transport queues all live in the "wolverine" schema of
        // the Memorith database. Wolverine creates or updates these tables itself at startup; they are not
        // part of the EF Core migrations.
        opts.UsePostgresqlPersistenceAndTransport(connectionString, MessagingOptions.Schema, MessagingOptions.Schema)
            .AutoProvision()
            .EnableDeterministicQueueOrdering()
            .EnableQueueNotifications();
        opts.AutoBuildMessageStorageOnStartup = AutoCreate.CreateOrUpdate;

        // The group id of a partitioned message is its partition key (the guest id for guest messages).
        opts.MessagePartitioning.ByMessage<IPartitionedMessage>(m => m.PartitionKey);

        if (role == MessagingRole.Processor)
        {
            // Global partitioning: each partition queue has one exclusive listener in the cluster, which hands
            // messages to a companion local queue that runs messages of the same group strictly one at a time
            // and different groups in parallel. Messages published here go straight to the local queue when
            // this process owns the partition.
            opts.MessagePartitioning.GlobalPartitioned(topology =>
            {
                topology.UseShardedPostgresqlQueues(MessagingOptions.PartitionQueueBaseName, options.Partitions);
                topology.MessagesImplementing<IPartitionedMessage>();
            });

            // Processors register the DbContext without EF Core's retrying strategy (transactional handlers need
            // explicit transactions), so transient database failures are retried here: the whole handler runs
            // again in a fresh transaction. After the last retry the message goes to Wolverine's dead letters.
            opts.Policies.OnException<NpgsqlException>(e => e.IsTransient)
                .Or<DbUpdateException>(e => e.InnerException is NpgsqlException { IsTransient: true })
                .RetryWithCooldown(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(2));
        }
        else
        {
            // Not a cluster member: no node registration, no agents, no listeners, so the leader never assigns
            // a partition to this process (exclusive listeners are distributed across all registered nodes).
            // The outbox stays transactional; after commit the envelopes are sent inline and deleted, and any
            // send that fails is left in the outbox for the workers' durability agent to recover.
            opts.Durability.Mode = DurabilityMode.ServerlessWithOutbox;
            opts.PublishWithMessageRoutingSource(
                new PartitionedPublishRouteSource(MessagingOptions.PartitionQueueBaseName, options.Partitions));
        }
    }
}
