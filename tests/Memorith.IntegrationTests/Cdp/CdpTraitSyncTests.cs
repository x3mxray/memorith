using System.Collections.Concurrent;
using System.Text.Json;
using Memorith.Core.Ai;
using Memorith.Core.Cdp;
using Memorith.Core.Guests;
using Memorith.Core.Memory;
using Memorith.Core.Messages;
using Memorith.Core.Tenancy;
using Memorith.Core.Verticals;
using Memorith.Infrastructure.Cdp;
using Memorith.Infrastructure.Messaging;
using Memorith.Infrastructure.Persistence;
using Memorith.Infrastructure.Profiles;
using Memorith.IntegrationTests.Caching;
using Memorith.IntegrationTests.Persistence;
using Memorith.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;

namespace Memorith.IntegrationTests.Cdp;

/// <summary>
/// The CdpSync role on Postgres and Wolverine (T4.2, ADR-0018): <c>MemoryChanged</c> → trait projection →
/// <c>cdp_sync_state</c> → the sink, with a recording fake in place of CDP.
/// </summary>
public class CdpTraitSyncTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Unchanged_traits_cause_no_cdp_call()
    {
        await using var host = await CdpSyncTestHost.StartAsync(postgres);
        var (tenantId, guestId) = await host.SeedGuestAsync("unchanged", browserId: "browser-1");
        await host.SeedFactAsync(tenantId, guestId, "travel_party", "family 2+2");

        (await host.SyncAsync(tenantId, guestId)).ShouldBe("synced");
        var write = host.Sink.Writes.ShouldHaveSingleItem();
        write.Target.BrowserId.ShouldBe("browser-1");
        write.Traits["memoryTravelParty"].ShouldBe("family", "the travel pack's trait values turn \"family 2+2\" into the party type");
        write.Traits.ShouldContainKey("memoryLastMemoryUpdate");
        write.RemovedKeys.ShouldBeEmpty();

        (await host.SyncAsync(tenantId, guestId)).ShouldBe("unchanged");
        (await host.SyncAsync(tenantId, guestId, "behaviour")).ShouldBe("unchanged");
        host.Sink.Writes.Count.ShouldBe(1);

        var state = (await host.StateAsync(tenantId, guestId)).ShouldNotBeNull();
        state.Status.ShouldBe(CdpSyncStatus.Synced);
        state.Sinks.ShouldBe("event");
        JsonDocument.Parse(state.Traits).RootElement.GetProperty("memoryTravelParty").GetString().ShouldBe("family");
    }

    [Fact]
    public async Task A_forgotten_fact_removes_its_key()
    {
        await using var host = await CdpSyncTestHost.StartAsync(postgres);
        var (tenantId, guestId) = await host.SeedGuestAsync("forget", browserId: "browser-2");
        await host.SeedFactAsync(tenantId, guestId, "travel_party", "family");
        var diet = await host.SeedFactAsync(tenantId, guestId, "diet", "vegetarian", FactAbout.Companion, "husband");
        await host.SyncAsync(tenantId, guestId);
        host.Sink.Writes[0].Traits["memoryDiet"].ShouldBe("vegetarian");

        await host.EraseFactAsync(tenantId, diet.Id);
        (await host.SyncAsync(tenantId, guestId, "explicit")).ShouldBe("synced");

        var second = host.Sink.Writes[1];
        second.Traits.ShouldNotContainKey("memoryDiet");
        second.RemovedKeys.ShouldBe(["memoryDiet"]);
        var state = (await host.StateAsync(tenantId, guestId)).ShouldNotBeNull();
        JsonDocument.Parse(state.Traits).RootElement.TryGetProperty("memoryDiet", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task A_guest_without_a_browser_id_waits_for_one()
    {
        await using var host = await CdpSyncTestHost.StartAsync(postgres);
        var (tenantId, guestId) = await host.SeedGuestAsync("no-target", browserId: null);
        await host.SeedFactAsync(tenantId, guestId, "travel_party", "couple");

        (await host.SyncAsync(tenantId, guestId)).ShouldBe("no_target");
        var state = (await host.StateAsync(tenantId, guestId)).ShouldNotBeNull();
        (state.Status, state.TraitsHash, state.RetryAt).ShouldBe((CdpSyncStatus.NoTarget, null, null));

        await host.LinkBrowserAsync(tenantId, guestId, "browser-3");
        (await host.SyncAsync(tenantId, guestId)).ShouldBe("synced", "the same traits, now with somewhere to send them");
        host.Sink.Writes.Last().Target.BrowserId.ShouldBe("browser-3");
    }

    [Fact]
    public async Task Synthetic_guests_are_skipped_and_a_refused_consent_clears_every_key()
    {
        await using var host = await CdpSyncTestHost.StartAsync(postgres);
        var (tenantId, persona) = await host.SeedGuestAsync("synthetic", browserId: "browser-p", synthetic: true);
        await host.SeedFactAsync(tenantId, persona, "travel_party", "solo");
        (await host.SyncAsync(tenantId, persona)).ShouldBe("synthetic");

        var (otherTenant, guestId) = await host.SeedGuestAsync("consent", browserId: "browser-4");
        await host.SeedFactAsync(otherTenant, guestId, "travel_party", "friends");
        await host.SyncAsync(otherTenant, guestId);
        await host.RefuseConsentAsync(otherTenant, guestId);

        (await host.SyncAsync(otherTenant, guestId)).ShouldBe("synced");
        var clear = host.Sink.Writes.Last();
        clear.Traits.ShouldBeEmpty();
        clear.RemovedKeys.ShouldBe(["memoryLastMemoryUpdate", "memoryTravelParty"]);
        host.Sink.Writes.ShouldNotContain(w => w.GuestId == persona);
    }

    [Fact]
    public async Task A_failed_write_is_recorded_and_retried_by_the_timer()
    {
        await using var host = await CdpSyncTestHost.StartAsync(postgres);
        var (tenantId, guestId) = await host.SeedGuestAsync("retry", browserId: "browser-5");
        await host.SeedFactAsync(tenantId, guestId, "travel_party", "family");
        host.Sink.FailNext(1);

        (await host.SyncAsync(tenantId, guestId)).ShouldBe("failed");
        var failed = (await host.StateAsync(tenantId, guestId)).ShouldNotBeNull();
        failed.Status.ShouldBe(CdpSyncStatus.Failed);
        failed.Attempts.ShouldBe(1);
        failed.RetryAt.ShouldNotBeNull();
        failed.TraitsHash.ShouldBeNull("CDP has nothing yet");
        failed.LastError!.ShouldContain("event: HttpRequestException");

        // The timer publishes CdpSyncDue once retry_at passes; the guest's handler syncs again.
        var synced = await host.WaitForStateAsync(tenantId, guestId, s => s.Status == CdpSyncStatus.Synced);
        synced.Attempts.ShouldBe(0);
        synced.RetryAt.ShouldBeNull();
        host.Sink.Writes.Count.ShouldBe(2, "the failed attempt and the retry");
    }

    [Fact]
    public async Task MemoryChanged_runs_the_profile_update_and_the_cdp_sync()
    {
        await using var host = await CdpSyncTestHost.StartAsync(postgres);
        var (tenantId, guestId) = await host.SeedGuestAsync("e2e", browserId: "browser-6");
        await host.SeedFactAsync(tenantId, guestId, "travel_season", "summer");

        await host.PublishMemoryChangedAsync(tenantId, guestId);

        var state = await host.WaitForStateAsync(tenantId, guestId, s => s.Status == CdpSyncStatus.Synced);
        JsonDocument.Parse(state.Traits).RootElement.GetProperty("memorySeason").GetString().ShouldBe("summer");
        (await host.ProfileExistsAsync(tenantId, guestId)).ShouldBeTrue("both MemoryChanged handlers ran");
    }

    [Fact]
    public async Task A_sink_failure_does_not_roll_back_the_profile_update()
    {
        await using var host = await CdpSyncTestHost.StartAsync(postgres, new Dictionary<string, string?> { ["Cdp:Sync:RetryDelay"] = "01:00:00", ["Cdp:Sync:MaxRetryDelay"] = "01:00:00" });
        var (tenantId, guestId) = await host.SeedGuestAsync("isolated", browserId: "browser-7");
        await host.SeedFactAsync(tenantId, guestId, "occasion", "anniversary");
        host.Sink.FailNext(1);

        await host.PublishMemoryChangedAsync(tenantId, guestId);

        var state = await host.WaitForStateAsync(tenantId, guestId, s => s.Status == CdpSyncStatus.Failed);
        state.RetryAt.ShouldNotBeNull();
        (await host.ProfileExistsAsync(tenantId, guestId)).ShouldBeTrue("the profile commits although CDP failed");
    }
}

/// <summary>A sink that records what it is asked to write and can fail on demand.</summary>
internal sealed class RecordingTraitSink : ICdpTraitSink
{
    private readonly ConcurrentQueue<CdpTraitWrite> _writes = new();
    private int _failures;

    public string Name => CdpTraitSinks.Event;

    public IReadOnlyList<CdpTraitWrite> Writes => [.. _writes];

    public void FailNext(int count) => Interlocked.Exchange(ref _failures, count);

    public Task<CdpSinkOutcome> WriteAsync(CdpTraitWrite write, CancellationToken cancellationToken = default)
    {
        _writes.Enqueue(write);
        if (Interlocked.Decrement(ref _failures) >= 0)
        {
            throw new HttpRequestException("CDP is down");
        }

        return Task.FromResult(write.Target.BrowserId is null ? CdpSinkOutcome.NoTarget : CdpSinkOutcome.Written);
    }
}

/// <summary>
/// A Workers-like host with the profile update and the CdpSync role (travel pack, sink <c>event</c> replaced by
/// <see cref="RecordingTraitSink"/>), Wolverine as a processor and a fast retry timer.
/// </summary>
internal sealed class CdpSyncTestHost : IAsyncDisposable
{
    private CdpSyncTestHost(IHost host, RecordingTraitSink sink)
    {
        Host = host;
        Sink = sink;
    }

    public IHost Host { get; }

    public RecordingTraitSink Sink { get; }

    private IServiceProvider Services => Host.Services;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<CdpSyncTestHost> StartAsync(PostgresFixture postgres, IDictionary<string, string?>? settings = null)
    {
        var connectionString = await CacheTestHost.CreateMigratedDatabaseAsync(postgres);
        var sink = new RecordingTraitSink();
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            DisableDefaults = true,
            ApplicationName = typeof(CdpSyncTestHost).Assembly.GetName().Name,
        });

        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:memorith"] = connectionString,
            ["Messaging:Transport"] = "postgres",
            ["Messaging:Partitions"] = "4",
            ["Vertical:Pack"] = "travel",
            ["Cdp:Sync:Enabled"] = "true",
            ["Cdp:Sinks:0"] = "event",
            ["Cdp:Sync:RetryDelay"] = "00:00:00.300",
            ["Cdp:Sync:MaxRetryDelay"] = "00:00:02",
            ["Cdp:Sync:TimerInterval"] = "00:00:00.200",
        });
        if (settings is not null)
        {
            builder.Configuration.AddInMemoryCollection(settings);
        }

        builder.Services.AddLogging();
        builder.Services.AddSingleton<IAiRoleResolver>(new FakeAiRoleResolver());
        builder.Services.AddSingleton<ICdpTraitSink>(sink);

        builder.AddMemorithPersistence(retryOnFailure: false);
        builder.AddMemorithGuestProfiles();
        builder.AddMemorithCdpSync();
        builder.AddMemorithMessaging(MessagingRole.Processor, opts =>
        {
            opts.ApplicationAssembly = typeof(CdpSyncTestHost).Assembly;
            opts.Discovery.DisableConventionalDiscovery();
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Durability.FirstHealthCheckExecution = TimeSpan.FromMilliseconds(100);
            opts.Durability.HealthCheckPollingTime = TimeSpan.FromSeconds(1);
            opts.Durability.CheckAssignmentPeriod = TimeSpan.FromSeconds(1);
        });

        var host = builder.Build();
        await host.StartAsync(Ct);
        return new CdpSyncTestHost(host, sink);
    }

    public async ValueTask DisposeAsync()
    {
        await Host.StopAsync(CancellationToken.None);
        Host.Dispose();
    }

    public async Task<(Guid TenantId, Guid GuestId)> SeedGuestAsync(string tenantName, string? browserId, bool synthetic = false)
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant(Guid.CreateVersion7(), tenantName, now);
        var guest = new Guest(Guid.CreateVersion7(), tenant.Id, now, synthetic);
        await using var scope = PostgresFixture.CreateScope(Services, tenant.Id);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        db.Tenants.Add(tenant);
        db.Guests.Add(guest);
        if (browserId is not null)
        {
            db.IdentityLinks.Add(new IdentityLink(Guid.CreateVersion7(), tenant.Id, guest.Id, IdentityKind.BrowserId, browserId, now));
        }

        await db.SaveChangesAsync(Ct);
        return (tenant.Id, guest.Id);
    }

    public async Task LinkBrowserAsync(Guid tenantId, Guid guestId, string browserId)
    {
        await using var scope = PostgresFixture.CreateScope(Services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        db.IdentityLinks.Add(new IdentityLink(Guid.CreateVersion7(), tenantId, guestId, IdentityKind.BrowserId, browserId, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync(Ct);
    }

    public async Task<MemoryFact> SeedFactAsync(Guid tenantId, Guid guestId, string subject, string value, FactAbout about = FactAbout.Self, string? relation = null)
    {
        var at = DateTimeOffset.UtcNow.AddMinutes(-5);
        var fact = MemoryFact.CreateCandidate(
            Guid.CreateVersion7(), tenantId, guestId, FactType.Attribute, subject, "is", JsonSerializer.Serialize(value), $"{subject} is {value}", 0.9,
            FactSource.Extraction, at);
        fact.SetAbout(about, relation);
        fact.Validate(at);
        fact.Activate(at);
        await using var scope = PostgresFixture.CreateScope(Services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        db.MemoryFacts.Add(fact);
        await db.SaveChangesAsync(Ct);
        return fact;
    }

    public async Task EraseFactAsync(Guid tenantId, Guid factId)
    {
        await using var scope = PostgresFixture.CreateScope(Services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        var fact = await db.MemoryFacts.SingleAsync(f => f.Id == factId, Ct);
        fact.Erase(DateTimeOffset.UtcNow);
        await db.SaveChangesAsync(Ct);
    }

    public async Task RefuseConsentAsync(Guid tenantId, Guid guestId)
    {
        await using var scope = PostgresFixture.CreateScope(Services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        db.Consents.Add(new Consent(Guid.CreateVersion7(), tenantId, guestId, ConsentPurpose.Personalization, false, "test", DateTimeOffset.UtcNow));
        await db.SaveChangesAsync(Ct);
    }

    /// <summary>Runs the sync directly, as the handler does, in a scope of the guest's tenant.</summary>
    public async Task<string> SyncAsync(Guid tenantId, Guid guestId, string trigger = "extraction")
    {
        await using var scope = PostgresFixture.CreateScope(Services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        return await scope.ServiceProvider.GetRequiredService<CdpTraitSync>().SyncAsync(tenantId, guestId, trigger, db, Ct);
    }

    public async Task PublishMemoryChangedAsync(Guid tenantId, Guid guestId)
    {
        await using var scope = PostgresFixture.CreateScope(Services, tenantId);
        await scope.ServiceProvider.GetRequiredService<MemorithDbContext>().Database.BeginTransactionAsync(Ct);
        await scope.ServiceProvider.GetRequiredService<IMessagePublisher>()
            .PublishAsync(new MemoryChanged(tenantId, guestId, MemoryChangeSource.Extraction, [], DateTimeOffset.UtcNow));
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(Ct);
    }

    public async Task<CdpSyncState?> StateAsync(Guid tenantId, Guid guestId)
    {
        await using var scope = PostgresFixture.CreateScope(Services, tenantId);
        return await scope.ServiceProvider.GetRequiredService<MemorithDbContext>().CdpSyncStates.AsNoTracking()
            .SingleOrDefaultAsync(s => s.GuestId == guestId, Ct);
    }

    public async Task<CdpSyncState> WaitForStateAsync(Guid tenantId, Guid guestId, Func<CdpSyncState, bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
        while (true)
        {
            if (await StateAsync(tenantId, guestId) is { } state && condition(state))
            {
                return state;
            }

            if (DateTimeOffset.UtcNow > deadline)
            {
                throw new TimeoutException($"cdp_sync_state of guest {guestId} never reached the expected state.");
            }

            await Task.Delay(100, Ct);
        }
    }

    public async Task<bool> ProfileExistsAsync(Guid tenantId, Guid guestId)
    {
        await using var scope = PostgresFixture.CreateScope(Services, tenantId);
        return await scope.ServiceProvider.GetRequiredService<MemorithDbContext>().GuestProfiles.AnyAsync(p => p.GuestId == guestId, Ct);
    }
}
