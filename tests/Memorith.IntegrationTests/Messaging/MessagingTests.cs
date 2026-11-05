using Memorith.Core.Messages;
using Memorith.Core.Signals;
using Memorith.Infrastructure.Messaging;
using Memorith.Infrastructure.Persistence;
using Memorith.IntegrationTests.Caching;
using Memorith.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;

namespace Memorith.IntegrationTests.Messaging;

public class MessagingTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_message_published_in_a_rolled_back_transaction_is_never_delivered()
    {
        var connectionString = await CacheTestHost.CreateMigratedDatabaseAsync(postgres);
        var probe = new MessageProbe();
        using var host = await MessagingTestHost.StartAsync(connectionString, MessagingRole.Processor, probe, solo: true);
        var (tenantId, guestId) = await TestData.SeedTenantWithGuestAsync(host.Services, "outbox");

        var rolledBack = TestData.Signal(tenantId, guestId, "evt-rolled-back");
        await using (var scope = PostgresFixture.CreateScope(host.Services, tenantId))
        {
            var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
            var transaction = await db.Database.BeginTransactionAsync(Ct);
            await using (transaction)
            {
                await scope.ServiceProvider.GetRequiredService<ISignalWriter>().WriteAsync(rolledBack, Ct);
                await scope.ServiceProvider.GetRequiredService<IMessagePublisher>()
                    .PublishAsync(new SignalReceived(tenantId, guestId, rolledBack.Id, rolledBack.Kind, rolledBack.OccurredAt));
                await transaction.RollbackAsync(Ct);
            }
        }

        var committed = TestData.Signal(tenantId, guestId, "evt-committed");
        await using (var scope = PostgresFixture.CreateScope(host.Services, tenantId))
        {
            // No explicit transaction: the first publish opens one and the signal write joins it.
            await scope.ServiceProvider.GetRequiredService<IMessagePublisher>()
                .PublishAsync(new SignalReceived(tenantId, guestId, committed.Id, committed.Kind, committed.OccurredAt));
            await scope.ServiceProvider.GetRequiredService<ISignalWriter>().WriteAsync(committed, Ct);
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(Ct);
        }

        await probe.WaitUntilAsync(p => p.Signals.Any(s => s.Message.SignalId == committed.Id), "the committed message");

        var handled = probe.Signals.ShouldHaveSingleItem();
        handled.Message.SignalId.ShouldBe(committed.Id);
        handled.TenantSeen.ShouldBe(tenantId, "the handler scope runs for the message's tenant");

        // The rolled-back message never reached Wolverine's tables, so nothing can ever deliver it later.
        (await CountEnvelopesMentioningAsync(connectionString, rolledBack.Id)).ShouldBe(0);
        (await CountEnvelopesMentioningAsync(connectionString, committed.Id)).ShouldBeGreaterThan(0);
        await using (var scope = PostgresFixture.CreateScope(host.Services, tenantId))
        {
            var signals = await scope.ServiceProvider.GetRequiredService<MemorithDbContext>().Signals
                .Select(s => s.Id).ToListAsync(Ct);
            signals.ShouldBe([committed.Id]);
        }

        await host.StopAsync(Ct);
    }

    [Fact]
    public async Task Messages_for_one_guest_run_in_order_while_other_guests_run_in_parallel()
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        var probe = new MessageProbe();
        using var host = await MessagingTestHost.StartAsync(connectionString, MessagingRole.Processor, probe, solo: true);
        var tenantId = Guid.CreateVersion7();
        var guestA = MessagingTestHost.GuestInPartition(0);
        var guestB = MessagingTestHost.GuestInPartition(1);

        // A1 blocks until its gate opens; A2..A20 are queued behind it in one transaction.
        await PublishAsync(host, tenantId, [new ProbeMessage(tenantId, guestA, 1, Gate: "a1"),
            .. Enumerable.Range(2, 19).Select(i => new ProbeMessage(tenantId, guestA, i))]);
        await probe.WaitUntilAsync(p => p.HasStarted(guestA, 1), "A1 to start");

        // Another guest is not held up by A1.
        await PublishAsync(host, tenantId, [.. Enumerable.Range(1, 5).Select(i => new ProbeMessage(tenantId, guestB, i))]);
        await probe.WaitUntilAsync(p => p.Runs.Count(r => r.GuestId == guestB) == 5, "guest B to finish while A1 is blocked");

        probe.Runs.ShouldNotContain(r => r.GuestId == guestA, "A1 is still blocked");
        probe.HasStarted(guestA, 2).ShouldBeFalse("A2 must wait for A1");

        probe.Open("a1");
        await probe.WaitUntilAsync(p => p.Runs.Count(r => r.GuestId == guestA) == 20, "all of guest A");

        var runsA = probe.Runs.Where(r => r.GuestId == guestA).ToList();
        runsA.Select(r => r.Sequence).ShouldBe(Enumerable.Range(1, 20), "same-guest messages are handled in publish order");
        for (var i = 1; i < runsA.Count; i++)
        {
            runsA[i].StartedAt.ShouldBeGreaterThanOrEqualTo(runsA[i - 1].FinishedAt, "same-guest messages never overlap");
        }

        probe.MaxConcurrency(guestA).ShouldBe(1);
        probe.Runs.Where(r => r.GuestId == guestB).Select(r => r.Sequence).ShouldBe(Enumerable.Range(1, 5));
        probe.Runs.ShouldAllBe(r => r.TenantSeen == tenantId);

        await host.StopAsync(Ct);
    }

    [Fact]
    public async Task A_publish_only_process_delivers_to_the_processor_in_order()
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        var processorProbe = new MessageProbe();
        var publisherProbe = new MessageProbe();
        using var processor = await MessagingTestHost.StartAsync(connectionString, MessagingRole.Processor, processorProbe, solo: false);
        using var publisher = await MessagingTestHost.StartAsync(connectionString, MessagingRole.PublishOnly, publisherProbe, solo: false);
        var tenantId = Guid.CreateVersion7();
        var guests = Enumerable.Range(0, MessagingTestHost.Partitions).Select(MessagingTestHost.GuestInPartition).ToList();

        // Every partition, ten messages per guest, published by the API-like process in one transaction.
        await PublishAsync(publisher, tenantId, [.. Enumerable.Range(1, 10)
            .SelectMany(i => guests.Select(g => new ProbeMessage(tenantId, g, i)))]);

        await processorProbe.WaitUntilAsync(p => p.Runs.Count == 10 * guests.Count, "all messages on the processor", TimeSpan.FromSeconds(90));

        foreach (var guest in guests)
        {
            processorProbe.Runs.Where(r => r.GuestId == guest).Select(r => r.Sequence)
                .ShouldBe(Enumerable.Range(1, 10), $"guest {guest} in publish order");
            processorProbe.MaxConcurrency(guest).ShouldBe(1);
        }

        publisherProbe.Runs.ShouldBeEmpty("the publish-only process never handles messages");

        await publisher.StopAsync(Ct);
        await processor.StopAsync(Ct);
    }

    private static async Task PublishAsync(IHost host, Guid tenantId, IReadOnlyList<ProbeMessage> messages)
    {
        await using var scope = PostgresFixture.CreateScope(host.Services, tenantId);
        var publisher = scope.ServiceProvider.GetRequiredService<IMessagePublisher>();
        foreach (var message in messages)
        {
            await publisher.PublishAsync(message);
        }

        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(Ct);
    }

    private static async Task<long> CountEnvelopesMentioningAsync(string connectionString, Guid id)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            $"""
            SELECT (SELECT count(*) FROM {MessagingOptions.Schema}.wolverine_incoming_envelopes WHERE position(convert_to(@id, 'UTF8') in body) > 0)
                 + (SELECT count(*) FROM {MessagingOptions.Schema}.wolverine_outgoing_envelopes WHERE position(convert_to(@id, 'UTF8') in body) > 0)
            """,
            connection);
        command.Parameters.AddWithValue("id", id.ToString());
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }
}
