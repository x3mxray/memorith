using Memorith.Core.Messages;
using Memorith.Core.Signals;
using Memorith.Infrastructure.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Memorith.Infrastructure.Tests.Messaging;

public class MessagingConfigurationTests
{
    private const string ConnectionString = "Host=localhost;Database=memorith";

    [Theory]
    [InlineData("rabbitmq")]
    [InlineData("azureservicebus")]
    [InlineData("kafka")]
    public void Broker_transports_are_not_supported_yet(string transport)
    {
        var ex = Should.Throw<NotSupportedException>(() => Register(new() { ["Messaging:Transport"] = transport }));

        ex.Message.ShouldContain("T5.4");
    }

    [Fact]
    public void Postgres_is_the_default_transport()
    {
        var services = Register([]);

        services.BuildServiceProvider().GetRequiredService<MessagingOptions>().Transport.ShouldBe(MessagingTransport.Postgres);
    }

    [Fact]
    public void Transport_names_bind_case_insensitively()
    {
        var services = Register(new() { ["Messaging:Transport"] = "postgres", ["Messaging:Partitions"] = "8" });

        var options = services.BuildServiceProvider().GetRequiredService<MessagingOptions>();
        options.Transport.ShouldBe(MessagingTransport.Postgres);
        options.Partitions.ShouldBe(8);
    }

    [Fact]
    public void Partitions_must_be_positive() =>
        Should.Throw<InvalidOperationException>(() => Register(new() { ["Messaging:Partitions"] = "0" }));

    [Fact]
    public void Guest_messages_are_partitioned_by_guest_and_catalog_changes_by_product()
    {
        var tenantId = Guid.CreateVersion7();
        var guestId = Guid.CreateVersion7();
        var productId = Guid.CreateVersion7();

        IPartitionedMessage[] guestMessages =
        [
            new SignalReceived(tenantId, guestId, Guid.CreateVersion7(), SignalKind.View, DateTimeOffset.UtcNow),
            new SessionStarted(tenantId, guestId, "s-1", DateTimeOffset.UtcNow),
            new ExtractionBatchReady(tenantId, guestId, Guid.CreateVersion7(), [Guid.CreateVersion7()], DateTimeOffset.UtcNow),
            new IdentityLinked(tenantId, guestId, Guid.CreateVersion7(), Core.Guests.IdentityKind.BrowserId, null, DateTimeOffset.UtcNow),
            new MemoryChanged(tenantId, guestId, MemoryChangeSource.Extraction, [], DateTimeOffset.UtcNow),
            new GuestErased(tenantId, guestId, Guid.CreateVersion7(), DateTimeOffset.UtcNow),
        ];

        guestMessages.ShouldAllBe(m => m.PartitionKey == guestId.ToString("N"));
        ((IPartitionedMessage)new CatalogChanged(tenantId, productId, "sku-1", CatalogChangeKind.Upserted, DateTimeOffset.UtcNow))
            .PartitionKey.ShouldBe(productId.ToString("N"));
    }

    [Fact]
    public void A_guest_always_maps_to_the_same_partition()
    {
        var key = Guid.CreateVersion7().ToString("N");

        var slot = PartitionedPublishRouteSource.SlotFor(key, 4);

        slot.ShouldBeInRange(0, 3);
        PartitionedPublishRouteSource.SlotFor(key, 4).ShouldBe(slot);
    }

    private static ServiceCollection Register(Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddMemorithMessaging(configuration, ConnectionString, MessagingRole.Processor);
        return services;
    }
}
