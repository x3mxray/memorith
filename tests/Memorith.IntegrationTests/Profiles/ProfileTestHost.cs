using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Memorith.Core.Ai;
using Memorith.Core.Behaviour;
using Memorith.Core.Guests;
using Memorith.Core.Memory;
using Memorith.Core.Messages;
using Memorith.Core.Recommendations;
using Memorith.Core.Signals;
using Memorith.Core.Tenancy;
using Memorith.Core.Verticals;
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
using Wolverine;

namespace Memorith.IntegrationTests.Profiles;

/// <summary>
/// Records finished <c>profile.build</c> spans (source <c>Memorith.Profiles</c>) per guest, so a test can wait for a
/// build that changed nothing. Guest ids are unique per test, so parallel test classes never see each other's builds.
/// </summary>
/// <remarks>
/// The build span ends inside the Wolverine handler, before Wolverine commits the handler's transaction, so a build
/// counts only once its outermost in-process parent (Wolverine's message span) has stopped too.
/// </remarks>
internal sealed class ProfileBuildProbe : IDisposable
{
    private readonly ActivityListener _listener;
    private readonly ConcurrentQueue<(Guid GuestId, string Outcome, string Trigger)> _builds = new();
    private readonly ConcurrentDictionary<string, (Guid GuestId, string Outcome, string Trigger)> _uncommitted = new();
    private readonly SemaphoreSlim _changed = new(0);

    public ProfileBuildProbe()
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == GuestProfileTelemetry.SourceName || source.Name.StartsWith("Wolverine", StringComparison.Ordinal),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.OperationName == "profile.build" && activity.GetTagItem("memorith.guest_id") is Guid guestId)
                {
                    var build = (guestId, activity.GetTagItem("memorith.profile.outcome") as string ?? "error",
                        activity.GetTagItem("memorith.profile.trigger") as string ?? string.Empty);
                    var root = activity.Parent;
                    while (root?.Parent is not null)
                    {
                        root = root.Parent;
                    }

                    if (root?.Id is { } rootId)
                    {
                        _uncommitted[rootId] = build;
                    }
                    else
                    {
                        Record(build);
                    }
                }
                else if (activity.Id is { } id && _uncommitted.TryRemove(id, out var committed))
                {
                    Record(committed);
                }
            },
        };
        ActivitySource.AddActivityListener(_listener);
    }

    private void Record((Guid GuestId, string Outcome, string Trigger) build)
    {
        _builds.Enqueue(build);
        _changed.Release();
    }

    public IReadOnlyList<(string Outcome, string Trigger)> For(Guid guestId) =>
        [.. _builds.Where(b => b.GuestId == guestId).Select(b => (b.Outcome, b.Trigger))];

    /// <summary>Waits until <paramref name="guestId"/> has had <paramref name="count"/> builds; returns the last one.</summary>
    public async Task<(string Outcome, string Trigger)> WaitForBuildAsync(Guid guestId, int count, TimeSpan? timeout = null)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(timeout ?? TimeSpan.FromSeconds(60));
        while (true)
        {
            var builds = For(guestId);
            if (builds.Count >= count)
            {
                return builds[count - 1];
            }

            try
            {
                await _changed.WaitAsync(cts.Token);
            }
            catch (OperationCanceledException) when (!TestContext.Current.CancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"Timed out waiting for build #{count} of guest {guestId} (saw {builds.Count}).");
            }
        }
    }

    public void Dispose()
    {
        _listener.Dispose();
        _changed.Dispose();
    }
}

/// <summary>
/// A Workers-like host for the Recommendation role's profile update: persistence as in Memorith.Workers (no EF
/// retrying strategy), messaging as a processor, <c>AddMemorithGuestProfiles</c> with the TestKit AI fakes (no real
/// model is ever called) and a fast deferred-embedding timer.
/// </summary>
internal sealed class ProfileTestHost : IAsyncDisposable
{
    private ProfileTestHost(IHost host, FakeAiRoleResolver ai, ProfileBuildProbe probe)
    {
        Host = host;
        Ai = ai;
        Builds = probe;
    }

    public IHost Host { get; }

    public FakeAiRoleResolver Ai { get; }

    public FakeEmbeddingGenerator Embeddings => Ai.Embeddings;

    public ProfileBuildProbe Builds { get; }

    public IServiceProvider Services => Host.Services;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<ProfileTestHost> StartAsync(PostgresFixture postgres, IDictionary<string, string?>? settings = null)
    {
        var connectionString = await CacheTestHost.CreateMigratedDatabaseAsync(postgres);
        var ai = new FakeAiRoleResolver();
        var probe = new ProfileBuildProbe();
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            DisableDefaults = true,
            ApplicationName = typeof(ProfileTestHost).Assembly.GetName().Name,
        });

        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:memorith"] = connectionString,
            ["Messaging:Transport"] = "postgres",
            ["Messaging:Partitions"] = "4",
            ["Catalog:FilterableAttributes:0"] = "material",
            ["Recommendation:Profile:EmbeddingRetryDelay"] = "00:00:01",
            ["Recommendation:Profile:TimerInterval"] = "00:00:00.200",
        });
        if (settings is not null)
        {
            builder.Configuration.AddInMemoryCollection(settings);
        }

        builder.Services.AddLogging();

        // Registered before the role, so AddMemorithAi's TryAdd keeps the fake.
        builder.Services.AddSingleton<IAiRoleResolver>(ai);

        builder.AddMemorithPersistence(retryOnFailure: false);
        builder.AddMemorithGuestProfiles();
        builder.AddMemorithMessaging(MessagingRole.Processor, opts =>
        {
            opts.ApplicationAssembly = typeof(ProfileTestHost).Assembly;
            opts.Discovery.DisableConventionalDiscovery();
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Durability.FirstHealthCheckExecution = TimeSpan.FromMilliseconds(100);
            opts.Durability.HealthCheckPollingTime = TimeSpan.FromSeconds(1);
            opts.Durability.CheckAssignmentPeriod = TimeSpan.FromSeconds(1);
        });

        var host = builder.Build();
        await host.StartAsync(Ct);
        return new ProfileTestHost(host, ai, probe);
    }

    public async ValueTask DisposeAsync()
    {
        await Host.StopAsync(CancellationToken.None);
        Host.Dispose();
        Builds.Dispose();
    }

    public async Task<(Guid TenantId, Guid GuestId)> SeedGuestAsync(string tenantName)
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant(Guid.CreateVersion7(), tenantName, now);
        var guest = new Guest(Guid.CreateVersion7(), tenant.Id, now);
        await using var scope = PostgresFixture.CreateScope(Services, tenant.Id);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        db.Tenants.Add(tenant);
        db.Guests.Add(guest);
        await db.SaveChangesAsync(Ct);
        return (tenant.Id, guest.Id);
    }

    /// <summary>An active fact as the write cycle leaves it.</summary>
    public async Task<MemoryFact> SeedFactAsync(
        Guid tenantId, Guid guestId, string subject, string predicate, string value, string text, double confidence = 0.9,
        FactAbout about = FactAbout.Self, string? aboutRelation = null)
    {
        var at = DateTimeOffset.UtcNow.AddDays(-1);
        var fact = MemoryFact.CreateCandidate(
            Guid.CreateVersion7(), tenantId, guestId, FactType.Preference, subject, predicate, JsonSerializer.Serialize(value), text, confidence,
            FactSource.Extraction, at);
        fact.SetAbout(about, aboutRelation);
        fact.Validate(at);
        fact.Activate(at);
        await using var scope = PostgresFixture.CreateScope(Services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        db.MemoryFacts.Add(fact);
        await db.SaveChangesAsync(Ct);
        return fact;
    }

    /// <summary>A fact as stored (read back from <c>memory_fact</c>).</summary>
    public async Task<MemoryFact> FactAsync(Guid tenantId, Guid factId)
    {
        await using var scope = PostgresFixture.CreateScope(Services, tenantId);
        return await scope.ServiceProvider.GetRequiredService<MemorithDbContext>().MemoryFacts.AsNoTracking().SingleAsync(f => f.Id == factId, Ct);
    }

    /// <summary>Erases a fact through its domain method (as a forget or a contradiction does).</summary>
    public async Task EraseFactAsync(Guid tenantId, Guid factId)
    {
        await using var scope = PostgresFixture.CreateScope(Services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        var fact = await db.MemoryFacts.SingleAsync(f => f.Id == factId, Ct);
        fact.Erase(DateTimeOffset.UtcNow);
        await db.SaveChangesAsync(Ct);
    }

    public async Task SeedAggregateAsync(Guid tenantId, Guid guestId, AffinityDimension dimension, string key, double score)
    {
        var now = DateTimeOffset.UtcNow;
        var aggregate = new BehaviourAggregate(tenantId, guestId, dimension, key, now);
        aggregate.Add(score, now, TimeSpan.FromDays(30));
        await using var scope = PostgresFixture.CreateScope(Services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        db.BehaviourAggregates.Add(aggregate);
        await db.SaveChangesAsync(Ct);
    }

    /// <summary>An ORDER signal listing <paramref name="skus"/> as lines, as intake stores it.</summary>
    public async Task SeedOrderAsync(Guid tenantId, Guid guestId, DateTimeOffset occurredAt, params string[] skus)
    {
        var items = new JsonArray([.. skus.Select(s => (JsonNode)new JsonObject { ["productId"] = s, ["quantity"] = 1 })]);
        var payload = new JsonObject { ["data"] = new JsonObject { ["items"] = items } };
        var signal = new Signal(Guid.CreateVersion7(), tenantId, guestId, SignalKind.Order, "evt-" + Guid.NewGuid().ToString("N"), "api",
            payload.ToJsonString(), occurredAt, DateTimeOffset.UtcNow);
        await using var scope = PostgresFixture.CreateScope(Services, tenantId);
        await scope.ServiceProvider.GetRequiredService<ISignalWriter>().WriteAsync(signal, Ct);
    }

    public async Task RefuseConsentAsync(Guid tenantId, Guid guestId)
    {
        await using var scope = PostgresFixture.CreateScope(Services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        db.Consents.Add(new Consent(Guid.CreateVersion7(), tenantId, guestId, ConsentPurpose.Profiling, false, "test", DateTimeOffset.UtcNow));
        await db.SaveChangesAsync(Ct);
    }

    /// <summary>Publishes <see cref="MemoryChanged"/> through the outbox, as the write cycle does.</summary>
    public async Task PublishMemoryChangedAsync(Guid tenantId, Guid guestId, MemoryChangeSource source = MemoryChangeSource.Extraction, params Guid[] factIds)
    {
        await using var scope = PostgresFixture.CreateScope(Services, tenantId);
        await scope.ServiceProvider.GetRequiredService<MemorithDbContext>().Database.BeginTransactionAsync(Ct);
        await scope.ServiceProvider.GetRequiredService<IMessagePublisher>()
            .PublishAsync(new MemoryChanged(tenantId, guestId, source, factIds, DateTimeOffset.UtcNow));
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(Ct);
    }

    /// <summary>Publishes <see cref="MemoryChanged"/> and waits for the resulting build (the <paramref name="buildNumber"/>-th of the guest).</summary>
    public async Task<string> ChangeAndWaitAsync(Guid tenantId, Guid guestId, int buildNumber, MemoryChangeSource source = MemoryChangeSource.Extraction)
    {
        await PublishMemoryChangedAsync(tenantId, guestId, source);
        return (await Builds.WaitForBuildAsync(guestId, buildNumber)).Outcome;
    }

    /// <summary>The profile through the read side (<see cref="IGuestProfileStore"/>).</summary>
    public async Task<GuestProfile?> ProfileAsync(Guid tenantId, Guid guestId, Guid? scopeTenant = null)
    {
        await using var scope = PostgresFixture.CreateScope(Services, scopeTenant ?? tenantId);
        return await scope.ServiceProvider.GetRequiredService<IGuestProfileStore>().GetAsync(tenantId, guestId, Ct);
    }

    /// <summary>The stored row (deferred-embedding state, text hash).</summary>
    public async Task<GuestProfileEntry?> RowAsync(Guid tenantId, Guid guestId)
    {
        await using var scope = PostgresFixture.CreateScope(Services, tenantId);
        return await scope.ServiceProvider.GetRequiredService<MemorithDbContext>().GuestProfiles.AsNoTracking()
            .SingleOrDefaultAsync(p => p.GuestId == guestId, Ct);
    }
}
