using System.Text.Json;
using Memorith.Core.Ai;
using Memorith.Core.Guests;
using Memorith.Core.Memory;
using Memorith.Core.Messages;
using Memorith.Core.Tenancy;
using Memorith.Infrastructure.Insights;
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

namespace Memorith.IntegrationTests.Insights;

/// <summary>
/// The Insights recorder on Postgres and Wolverine (T4d.9): <c>MemoryChanged</c> → the same trait projection as the CDP
/// sync → <c>trait_membership</c> intervals.
/// </summary>
public class TraitMembershipRecorderTests(PostgresFixture postgres)
{
    [Fact]
    public async Task A_changed_trait_closes_the_old_segment_and_opens_the_new_one()
    {
        await using var host = await InsightsRecorderTestHost.StartAsync(postgres);
        var (tenantId, guestId) = await host.SeedGuestAsync("change");
        var party = await host.SeedFactAsync(tenantId, guestId, "travel_party", "family 2+2");
        await host.SeedFactAsync(tenantId, guestId, "diet", "Vegetarian");

        (await host.RecordAsync(tenantId, guestId)).ShouldBe("recorded");
        var first = await host.MembershipsAsync(tenantId, guestId);
        first.Where(m => m.IsOpen).Select(m => (m.Trait, m.Value)).ShouldBe([("diet", "vegetarian"), ("travelParty", "family")], ignoreOrder: true);
        first.ShouldNotContain(m => m.Trait == "lastMemoryUpdate", "a date trait is not a segment");

        (await host.RecordAsync(tenantId, guestId)).ShouldBe("unchanged");

        await host.EraseFactAsync(tenantId, party.Id);
        await host.SeedFactAsync(tenantId, guestId, "travel_party", "a group of friends");
        (await host.RecordAsync(tenantId, guestId)).ShouldBe("recorded");

        var second = await host.MembershipsAsync(tenantId, guestId);
        var family = second.Single(m => m.Value == "family");
        family.ValidTo.ShouldNotBeNull();
        second.Single(m => m.Value == "friends").IsOpen.ShouldBeTrue();
        second.Single(m => m.Trait == "diet").IsOpen.ShouldBeTrue("an unchanged segment stays open");
        second.Count.ShouldBe(3);
    }

    [Fact]
    public async Task Synthetic_guests_are_never_recorded_and_refused_consent_or_a_merge_closes_every_segment()
    {
        await using var host = await InsightsRecorderTestHost.StartAsync(postgres);
        var (tenantId, persona) = await host.SeedGuestAsync("synthetic", synthetic: true);
        await host.SeedFactAsync(tenantId, persona, "travel_party", "solo");
        (await host.RecordAsync(tenantId, persona)).ShouldBe("synthetic");
        (await host.MembershipsAsync(tenantId, persona)).ShouldBeEmpty();

        var (consentTenant, refusing) = await host.SeedGuestAsync("consent");
        await host.SeedFactAsync(consentTenant, refusing, "travel_party", "couple");
        await host.RecordAsync(consentTenant, refusing);
        await host.RefuseConsentAsync(consentTenant, refusing);
        (await host.RecordAsync(consentTenant, refusing)).ShouldBe("recorded");
        (await host.MembershipsAsync(consentTenant, refusing)).ShouldAllBe(m => !m.IsOpen);

        var (mergeTenant, source) = await host.SeedGuestAsync("merge");
        var target = await host.AddGuestAsync(mergeTenant);
        await host.SeedFactAsync(mergeTenant, source, "travel_party", "family");
        await host.RecordAsync(mergeTenant, source);
        await host.MergeAsync(mergeTenant, source, target);
        (await host.RecordAsync(mergeTenant, source)).ShouldBe("guest_inactive");
        (await host.MembershipsAsync(mergeTenant, source)).ShouldAllBe(m => !m.IsOpen);
    }

    [Fact]
    public async Task MemoryChanged_records_the_segments_next_to_the_profile_update()
    {
        await using var host = await InsightsRecorderTestHost.StartAsync(postgres);
        var (tenantId, guestId) = await host.SeedGuestAsync("e2e");
        await host.SeedFactAsync(tenantId, guestId, "occasion", "anniversary");

        await host.PublishMemoryChangedAsync(tenantId, guestId);

        var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
        while ((await host.MembershipsAsync(tenantId, guestId)).Count == 0)
        {
            DateTimeOffset.UtcNow.ShouldBeLessThan(deadline, "the MemoryChanged handler never recorded the segment");
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }

        (await host.MembershipsAsync(tenantId, guestId)).ShouldHaveSingleItem().Value.ShouldBe("anniversary");
        (await host.ProfileExistsAsync(tenantId, guestId)).ShouldBeTrue("both MemoryChanged handlers ran");
    }

    [Fact]
    public async Task The_backfill_starts_memberships_at_the_last_memory_change_and_is_idempotent()
    {
        await using var host = await InsightsRecorderTestHost.StartAsync(postgres);
        var (tenantId, guestId) = await host.SeedGuestAsync("backfill");
        var fact = await host.SeedFactAsync(tenantId, guestId, "travel_season", "summer");
        var backfill = new TraitMembershipBackfill(host.Host.Services.GetRequiredService<IServiceScopeFactory>());

        var result = (await backfill.RunAsync("backfill", TestContext.Current.CancellationToken)).ShouldHaveSingleItem();
        (result.Guests, result.Recorded).ShouldBe((1, 1));
        var membership = (await host.MembershipsAsync(tenantId, guestId)).ShouldHaveSingleItem();
        membership.ValidFrom.ShouldBe(fact.UpdatedAt, TimeSpan.FromMilliseconds(1));

        (await backfill.RunAsync("backfill", TestContext.Current.CancellationToken)).ShouldHaveSingleItem().Unchanged.ShouldBe(1);
        (await host.MembershipsAsync(tenantId, guestId)).Count.ShouldBe(1);
    }
}

/// <summary>A Workers-like host with the profile update and the Insights recorder (travel pack), Wolverine as a processor.</summary>
internal sealed class InsightsRecorderTestHost : IAsyncDisposable
{
    private InsightsRecorderTestHost(IHost host) => Host = host;

    public IHost Host { get; }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<InsightsRecorderTestHost> StartAsync(PostgresFixture postgres)
    {
        var connectionString = await CacheTestHost.CreateMigratedDatabaseAsync(postgres);
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            DisableDefaults = true,
            ApplicationName = typeof(InsightsRecorderTestHost).Assembly.GetName().Name,
        });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:memorith"] = connectionString,
            ["Messaging:Transport"] = "postgres",
            ["Messaging:Partitions"] = "4",
            ["Vertical:Pack"] = "travel",
        });
        builder.Services.AddLogging();
        builder.Services.AddSingleton<IAiRoleResolver>(new FakeAiRoleResolver());
        builder.AddMemorithPersistence(retryOnFailure: false);
        builder.AddMemorithGuestProfiles();
        builder.AddMemorithInsightsRecorder();
        builder.Services.AddMemorithInsightsBackfill(builder.Configuration);
        builder.AddMemorithMessaging(MessagingRole.Processor, opts =>
        {
            opts.ApplicationAssembly = typeof(InsightsRecorderTestHost).Assembly;
            opts.Discovery.DisableConventionalDiscovery();
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Durability.FirstHealthCheckExecution = TimeSpan.FromMilliseconds(100);
            opts.Durability.HealthCheckPollingTime = TimeSpan.FromSeconds(1);
            opts.Durability.CheckAssignmentPeriod = TimeSpan.FromSeconds(1);
        });

        var host = builder.Build();
        await host.StartAsync(Ct);
        return new InsightsRecorderTestHost(host);
    }

    public async ValueTask DisposeAsync()
    {
        await Host.StopAsync(CancellationToken.None);
        Host.Dispose();
    }

    public async Task<(Guid TenantId, Guid GuestId)> SeedGuestAsync(string tenantName, bool synthetic = false)
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant(Guid.CreateVersion7(), tenantName, now);
        var guest = new Guest(Guid.CreateVersion7(), tenant.Id, now.AddDays(-1), synthetic);
        await using var scope = PostgresFixture.CreateScope(Host.Services, tenant.Id);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        db.Tenants.Add(tenant);
        db.Guests.Add(guest);
        await db.SaveChangesAsync(Ct);
        return (tenant.Id, guest.Id);
    }

    public async Task<Guid> AddGuestAsync(Guid tenantId)
    {
        var guest = new Guest(Guid.CreateVersion7(), tenantId, DateTimeOffset.UtcNow);
        await using var scope = PostgresFixture.CreateScope(Host.Services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        db.Guests.Add(guest);
        await db.SaveChangesAsync(Ct);
        return guest.Id;
    }

    public async Task<MemoryFact> SeedFactAsync(Guid tenantId, Guid guestId, string subject, string value)
    {
        var at = DateTimeOffset.UtcNow.AddMinutes(-5);
        var fact = MemoryFact.CreateCandidate(
            Guid.CreateVersion7(), tenantId, guestId, FactType.Attribute, subject, "is", JsonSerializer.Serialize(value), $"{subject} is {value}", 0.9,
            FactSource.Extraction, at);
        fact.Validate(at);
        fact.Activate(at);
        await using var scope = PostgresFixture.CreateScope(Host.Services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        db.MemoryFacts.Add(fact);
        await db.SaveChangesAsync(Ct);
        return fact;
    }

    public async Task EraseFactAsync(Guid tenantId, Guid factId)
    {
        await using var scope = PostgresFixture.CreateScope(Host.Services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        (await db.MemoryFacts.SingleAsync(f => f.Id == factId, Ct)).Erase(DateTimeOffset.UtcNow);
        await db.SaveChangesAsync(Ct);
    }

    public async Task RefuseConsentAsync(Guid tenantId, Guid guestId)
    {
        await using var scope = PostgresFixture.CreateScope(Host.Services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        db.Consents.Add(new Consent(Guid.CreateVersion7(), tenantId, guestId, ConsentPurpose.Personalization, false, "test", DateTimeOffset.UtcNow));
        await db.SaveChangesAsync(Ct);
    }

    public async Task MergeAsync(Guid tenantId, Guid sourceId, Guid targetId)
    {
        await using var scope = PostgresFixture.CreateScope(Host.Services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        (await db.Guests.SingleAsync(g => g.Id == sourceId, Ct)).MergeInto(targetId);
        await db.SaveChangesAsync(Ct);
    }

    /// <summary>Runs the recorder directly, as the handler does, in a scope of the guest's tenant.</summary>
    public async Task<string> RecordAsync(Guid tenantId, Guid guestId)
    {
        await using var scope = PostgresFixture.CreateScope(Host.Services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        return await scope.ServiceProvider.GetRequiredService<TraitMembershipRecorder>().RecordAsync(tenantId, guestId, "extraction", db, Ct);
    }

    public async Task PublishMemoryChangedAsync(Guid tenantId, Guid guestId)
    {
        await using var scope = PostgresFixture.CreateScope(Host.Services, tenantId);
        await scope.ServiceProvider.GetRequiredService<MemorithDbContext>().Database.BeginTransactionAsync(Ct);
        await scope.ServiceProvider.GetRequiredService<IMessagePublisher>()
            .PublishAsync(new MemoryChanged(tenantId, guestId, MemoryChangeSource.Extraction, [], DateTimeOffset.UtcNow));
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(Ct);
    }

    public async Task<List<TraitMembershipPeriod>> MembershipsAsync(Guid tenantId, Guid guestId)
    {
        await using var scope = PostgresFixture.CreateScope(Host.Services, tenantId);
        return await scope.ServiceProvider.GetRequiredService<MemorithDbContext>().TraitMemberships.AsNoTracking()
            .Where(m => m.GuestId == guestId)
            .ToListAsync(Ct);
    }

    public async Task<bool> ProfileExistsAsync(Guid tenantId, Guid guestId)
    {
        await using var scope = PostgresFixture.CreateScope(Host.Services, tenantId);
        return await scope.ServiceProvider.GetRequiredService<MemorithDbContext>().GuestProfiles.AnyAsync(p => p.GuestId == guestId, Ct);
    }
}
