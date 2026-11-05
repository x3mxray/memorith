using System.Collections.Concurrent;
using Memorith.Core.Memory;
using Memorith.Core.Messages;
using Memorith.Infrastructure.Memory;
using Memorith.Infrastructure.Persistence;
using Memorith.IntegrationTests.Persistence;
using Memorith.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Memorith.IntegrationTests.Memory;

public class FactExpiryServiceTests(PostgresFixture postgres)
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Due_intents_of_every_tenant_expire_with_one_audit_row_each()
    {
        var clock = new FakeClock(T0);
        await using var services = await CreateServicesAsync(clock, batchSize: 500);
        var (tenantA, guestA) = await TestData.SeedTenantWithGuestAsync(services, "a");
        var (tenantB, guestB) = await TestData.SeedTenantWithGuestAsync(services, "b");

        var dueA = await AddActiveFactAsync(services, tenantA, guestA, expiresAt: T0.AddHours(1));
        var dueA2 = await AddActiveFactAsync(services, tenantA, guestA, expiresAt: T0.AddMinutes(30));
        var dueB = await AddActiveFactAsync(services, tenantB, guestB, expiresAt: T0.AddHours(2));
        var notDue = await AddActiveFactAsync(services, tenantA, guestA, expiresAt: T0.AddDays(10));
        var noExpiry = await AddActiveFactAsync(services, tenantB, guestB, expiresAt: null);

        clock.Set(T0.AddHours(2)); // exactly at dueB's expiry: expires_at <= now counts as due
        var expired = await services.GetRequiredService<FactExpiryService>().ExpireDueAsync(Ct);

        expired.ShouldBe(3);
        await using var scope = PostgresFixture.CreateScope(services, tenantId: null);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        var facts = await db.MemoryFacts.IgnoreQueryFilters([MemorithDbContext.TenantFilter]).ToDictionaryAsync(f => f.Id, Ct);
        foreach (var id in new[] { dueA, dueA2, dueB })
        {
            facts[id].Status.ShouldBe(FactStatus.Expired);
            facts[id].ValidTo.ShouldBe(T0.AddHours(2));
        }

        facts[notDue].Status.ShouldBe(FactStatus.Active);
        facts[noExpiry].Status.ShouldBe(FactStatus.Active);

        var audits = await db.FactAudits.IgnoreQueryFilters([MemorithDbContext.TenantFilter])
            .Where(a => a.Action == FactAuditAction.Expire).ToListAsync(Ct);
        audits.Select(a => a.FactId).OrderBy(id => id).ShouldBe(new[] { dueA, dueA2, dueB }.OrderBy(id => id));
        foreach (var audit in audits)
        {
            audit.Action.ShouldBe(FactAuditAction.Expire);
            audit.Actor.ShouldBe(FactActors.FactExpiry);
            audit.At.ShouldBe(T0.AddHours(2));
            audit.SignalIds.ShouldBeEmpty();
            audit.TenantId.ShouldBe(facts[audit.FactId].TenantId);
            audit.GuestId.ShouldBe(facts[audit.FactId].GuestId);
            audit.Before!.ShouldContain("\"status\": \"active\"");
            audit.After!.ShouldContain("\"status\": \"expired\"");
        }

        // One MemoryChanged per guest, committed with the batch (outbox).
        var published = services.GetRequiredService<PublishedMessages>().OfType<MemoryChanged>().ToList();
        published.Count.ShouldBe(2);
        published.ShouldAllBe(m => m.Source == MemoryChangeSource.Expiry && m.ChangedAt == T0.AddHours(2));
        published.Single(m => m.GuestId == guestA).FactIds.ShouldBe([dueA, dueA2], ignoreOrder: true);
        published.Single(m => m.GuestId == guestA).TenantId.ShouldBe(tenantA);
        published.Single(m => m.GuestId == guestB).FactIds.ShouldBe([dueB]);

        // A second run finds nothing more to do and writes no further audit rows.
        (await services.GetRequiredService<FactExpiryService>().ExpireDueAsync(Ct)).ShouldBe(0);
        (await db.FactAudits.IgnoreQueryFilters([MemorithDbContext.TenantFilter])
            .CountAsync(a => a.Action == FactAuditAction.Expire, Ct)).ShouldBe(3);
    }

    [Fact]
    public async Task Only_active_facts_expire()
    {
        var clock = new FakeClock(T0);
        await using var services = await CreateServicesAsync(clock, batchSize: 500);
        var (tenantId, guestId) = await TestData.SeedTenantWithGuestAsync(services, "a");

        var superseded = await AddActiveFactAsync(services, tenantId, guestId, expiresAt: T0.AddHours(1));
        var replacement = await AddActiveFactAsync(services, tenantId, guestId, expiresAt: null);
        await using (var scope = PostgresFixture.CreateScope(services, tenantId))
        {
            var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
            var fact = await db.MemoryFacts.SingleAsync(f => f.Id == superseded, Ct);
            fact.Supersede(replacement, T0.AddMinutes(5));
            await db.SaveChangesAsync(Ct);
        }

        clock.Set(T0.AddDays(1));
        (await services.GetRequiredService<FactExpiryService>().ExpireDueAsync(Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task Concurrent_runs_in_small_batches_expire_each_fact_exactly_once()
    {
        const int count = 23;
        var clock = new FakeClock(T0);
        await using var podA = await CreateServicesAsync(clock, batchSize: 4);
        var connectionString = podA.GetRequiredService<IConfiguration>()["ConnectionStrings:memorith"]!;
        await using var podB = BuildServices(connectionString, clock, batchSize: 3);
        var (tenantId, guestId) = await TestData.SeedTenantWithGuestAsync(podA, "a");
        for (var i = 0; i < count; i++)
        {
            await AddActiveFactAsync(podA, tenantId, guestId, expiresAt: T0.AddMinutes(i));
        }

        clock.Set(T0.AddHours(1));
        var runs = await Task.WhenAll(
            podA.GetRequiredService<FactExpiryService>().ExpireDueAsync(Ct),
            podB.GetRequiredService<FactExpiryService>().ExpireDueAsync(Ct),
            podA.GetRequiredService<FactExpiryService>().ExpireDueAsync(Ct));

        runs.Sum().ShouldBe(count);
        await using var scope = PostgresFixture.CreateScope(podA, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        (await db.MemoryFacts.CountAsync(f => f.Status == FactStatus.Expired, Ct)).ShouldBe(count);
        var audits = await db.FactAudits.Where(a => a.Action == FactAuditAction.Expire).Select(a => a.FactId).ToListAsync(Ct);
        audits.Count.ShouldBe(count);
        audits.Distinct().Count().ShouldBe(count);
    }

    private async Task<ServiceProvider> CreateServicesAsync(FakeClock clock, int batchSize)
    {
        var services = BuildServices(await postgres.CreateDatabaseAsync(), clock, batchSize);
        await MemorithDatabaseMigrator.MigrateAsync(services, Ct);
        return services;
    }

    private static ServiceProvider BuildServices(string connectionString, FakeClock clock, int batchSize)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:memorith"] = connectionString,
                ["Memory:Expiry:Enabled"] = "false", // the tests call ExpireDueAsync directly
                ["Memory:Expiry:BatchSize"] = batchSize.ToString(System.Globalization.CultureInfo.InvariantCulture),
            })
            .Build();

        return new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConfiguration>(configuration)
            .AddSingleton<TimeProvider>(clock)
            .AddMemorithPersistence(connectionString)
            .AddMemorithFactExpiry(configuration)
            .AddSingleton<PublishedMessages>()
            .AddScoped<RecordingOutbox>()
            .AddScoped<IMessagePublisher>(sp => sp.GetRequiredService<RecordingOutbox>())
            .AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<RecordingOutbox>())
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    }

    private static async Task<Guid> AddActiveFactAsync(IServiceProvider services, Guid tenantId, Guid guestId, DateTimeOffset? expiresAt)
    {
        var fact = MemoryFact.CreateCandidate(
            Guid.CreateVersion7(),
            tenantId,
            guestId,
            FactType.Intent,
            "gift",
            "buying_for",
            """{"recipient": "daughter"}""",
            "Buying a gift for their daughter",
            0.8,
            FactSource.Extraction,
            T0,
            expiresAt);
        fact.Validate(T0);
        fact.Activate(T0);

        await using var scope = PostgresFixture.CreateScope(services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        db.MemoryFacts.Add(fact);
        db.FactAudits.Add(FactAudit.For(fact, FactAuditAction.Add, before: null, FactActors.Model("fake", "extraction.v1"), [], T0));
        await db.SaveChangesAsync(Ct);
        return fact.Id;
    }
}

/// <summary>Messages committed by <see cref="RecordingOutbox"/> (the expiry tests run without Wolverine).</summary>
internal sealed class PublishedMessages : ConcurrentQueue<object>;

/// <summary>
/// A stand-in for the Wolverine outbox: published messages are kept with the scope and recorded only when the
/// transaction commits.
/// </summary>
internal sealed class RecordingOutbox(MemorithDbContext db, PublishedMessages published) : IMessagePublisher, IUnitOfWork
{
    private readonly List<object> _pending = [];

    public ValueTask PublishAsync<TMessage>(TMessage message)
        where TMessage : class, IMemorithMessage
    {
        _pending.Add(message);
        return ValueTask.CompletedTask;
    }

    public async Task CommitAsync(CancellationToken cancellationToken = default)
    {
        await db.SaveChangesAsync(cancellationToken);
        if (db.Database.CurrentTransaction is { } transaction)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        foreach (var message in _pending)
        {
            published.Enqueue(message);
        }

        _pending.Clear();
    }
}