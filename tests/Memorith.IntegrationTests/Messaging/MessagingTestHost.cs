using Memorith.Infrastructure.Messaging;
using Memorith.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;

namespace Memorith.IntegrationTests.Messaging;

internal static class MessagingTestHost
{
    public const int Partitions = 4;

    /// <summary>
    /// Starts a host with persistence and messaging on <paramref name="connectionString"/>. A processor host
    /// discovers the test handlers; a publish-only host has none.
    /// </summary>
    /// <remarks>
    /// <c>solo</c>: Solo durability, where the node runs every agent itself, so partition listeners start at
    /// once. Otherwise Balanced, the production mode, where the cluster leader assigns each partition to one node.
    /// </remarks>
    public static async Task<IHost> StartAsync(string connectionString, MessagingRole role, MessageProbe probe, bool solo)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            DisableDefaults = true,
            ApplicationName = typeof(MessagingTestHost).Assembly.GetName().Name,
        });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:memorith"] = connectionString,
            ["Messaging:Transport"] = "postgres",
            ["Messaging:Partitions"] = Partitions.ToString(System.Globalization.CultureInfo.InvariantCulture),
        });
        builder.Services.AddLogging();
        builder.Services.AddSingleton(probe);
        builder.Services.AddMemorithPersistence(connectionString);
        builder.AddMemorithMessaging(role, opts =>
        {
            opts.ApplicationAssembly = typeof(MessagingTestHost).Assembly;
            opts.Discovery.DisableConventionalDiscovery();
            if (role == MessagingRole.Processor)
            {
                opts.Discovery.IncludeType(typeof(ProbeMessageHandler));
                opts.Discovery.IncludeType(typeof(SignalReceivedHandler));
                opts.Durability.Mode = solo ? DurabilityMode.Solo : DurabilityMode.Balanced;
            }

            opts.Durability.FirstHealthCheckExecution = TimeSpan.FromMilliseconds(100);
            opts.Durability.HealthCheckPollingTime = TimeSpan.FromSeconds(1);
            opts.Durability.CheckAssignmentPeriod = TimeSpan.FromSeconds(1);
        });

        var host = builder.Build();
        await host.StartAsync(TestContext.Current.CancellationToken);
        return host;
    }

    /// <summary>A guest id whose messages go to <paramref name="partition"/> (0-based).</summary>
    public static Guid GuestInPartition(int partition)
    {
        while (true)
        {
            var guestId = Guid.CreateVersion7();
            if (PartitionedPublishRouteSource.SlotFor(guestId.ToString("N"), Partitions) == partition)
            {
                return guestId;
            }
        }
    }
}
