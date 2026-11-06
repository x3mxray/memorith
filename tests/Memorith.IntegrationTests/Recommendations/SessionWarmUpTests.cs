using System.Collections.Concurrent;
using System.Diagnostics;
using Memorith.Core.Ai;
using Memorith.Core.Messages;
using Memorith.Core.Recommendations;
using Memorith.Infrastructure.Caching;
using Memorith.Infrastructure.Messaging;
using Memorith.Infrastructure.Persistence;
using Memorith.Infrastructure.Recommendations;
using Memorith.IntegrationTests.Caching;
using Memorith.IntegrationTests.Persistence;
using Memorith.TestKit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;

namespace Memorith.IntegrationTests.Recommendations;

/// <summary>Finished warm-up spans per guest, with their per-slot counts.</summary>
internal sealed class WarmUpProbe : IDisposable
{
    private readonly ActivityListener _listener;
    private readonly ConcurrentQueue<(Guid GuestId, string Outcome, int Computed, int Fresh)> _runs = new();
    private readonly SemaphoreSlim _changed = new(0);

    public WarmUpProbe()
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == RecommendationServingTelemetry.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.OperationName == RecommendationServingTelemetry.WarmUpSpan
                    && activity.GetTagItem(RecommendationServingTelemetry.GuestTag) is Guid guestId)
                {
                    _runs.Enqueue((
                        guestId,
                        activity.GetTagItem("memorith.recommendations.warmup.outcome") as string ?? "error",
                        activity.GetTagItem("memorith.recommendations.warmup.computed") as int? ?? 0,
                        activity.GetTagItem("memorith.recommendations.warmup.fresh") as int? ?? 0));
                    _changed.Release();
                }
            },
        };
        ActivitySource.AddActivityListener(_listener);
    }

    public async Task<(string Outcome, int Computed, int Fresh)> WaitAsync(Guid guestId, int count)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(60));
        while (true)
        {
            var runs = _runs.Where(r => r.GuestId == guestId).ToList();
            if (runs.Count >= count)
            {
                var run = runs[count - 1];
                return (run.Outcome, run.Computed, run.Fresh);
            }

            await _changed.WaitAsync(cts.Token);
        }
    }

    public void Dispose()
    {
        _listener.Dispose();
        _changed.Dispose();
    }
}

/// <summary>
/// The Recommendation role's session warm-up end to end (T3.4): a Workers-like host (no EF retrying strategy,
/// Wolverine processor, Postgres L2 cache) with <c>AddMemorithSessionWarmUp</c>. No model is ever called.
/// </summary>
public sealed class SessionWarmUpTests(PostgresFixture postgres) : IAsyncLifetime
{
    private IHost _host = null!;
    private WarmUpProbe _probe = null!;
    private RecoServingData _data = null!;
    private readonly FakeAiRoleResolver _ai = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        var connectionString = await CacheTestHost.CreateMigratedDatabaseAsync(postgres);
        _probe = new WarmUpProbe();
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            DisableDefaults = true,
            ApplicationName = typeof(SessionWarmUpTests).Assembly.GetName().Name,
        });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:memorith"] = connectionString,
            ["Messaging:Transport"] = "postgres",
            ["Messaging:Partitions"] = "4",
            ["Cache:L2"] = "postgres",
            ["Cache:Postgres:CleanupEnabled"] = "false",
        });
        builder.Services.AddLogging();
        builder.Services.AddSingleton<IAiRoleResolver>(_ai);
        builder.AddMemorithPersistence(retryOnFailure: false);
        builder.AddMemorithCaching();
        builder.AddMemorithSessionWarmUp();
        builder.AddMemorithMessaging(MessagingRole.Processor, opts =>
        {
            opts.ApplicationAssembly = typeof(SessionWarmUpTests).Assembly;
            opts.Discovery.DisableConventionalDiscovery();
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Durability.FirstHealthCheckExecution = TimeSpan.FromMilliseconds(100);
            opts.Durability.HealthCheckPollingTime = TimeSpan.FromSeconds(1);
            opts.Durability.CheckAssignmentPeriod = TimeSpan.FromSeconds(1);
        });

        _host = builder.Build();
        await _host.StartAsync(Ct);
        _data = new RecoServingData(_host.Services, connectionString);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync(CancellationToken.None);
        _host.Dispose();
        _probe.Dispose();
    }

    [Fact]
    public async Task SessionStarted_caches_a_list_for_each_slot_and_a_second_one_within_the_TTL_does_not_recompute()
    {
        var tenantId = await _data.TenantAsync("warm");
        var guestId = await _data.GuestAsync(tenantId, "browser-warm");
        await _data.ProductAsync(tenantId, "A", RecoServingData.Vec((0, 1)));
        await _data.ProductAsync(tenantId, "B", RecoServingData.Vec((0, 1), (1, 1)));
        await _data.ProductAsync(tenantId, "C", RecoServingData.Vec((1, 1)));
        var hash = await _data.ProfileAsync(tenantId, guestId, RecoServingData.Vec((0, 1)));

        await PublishAsync(new SessionStarted(tenantId, guestId, "s-1", DateTimeOffset.UtcNow));
        (await _probe.WaitAsync(guestId, 1)).ShouldBe(("computed", 3, 0));

        var keys = await WaitForKeysAsync(tenantId, guestId, 3);
        keys.ShouldBe(
            [.. new[] { "cart", "home", "pdp" }.Select(slot => RecommendationSessionCache.Key(tenantId, guestId, slot, hash))],
            ignoreOrder: true);

        // The cached list is the engine's ranking: A (same direction as the profile) first.
        var cache = _host.Services.GetRequiredService<RecommendationSessionCache>();
        var profile = new GuestProfile { GuestId = guestId, Embedding = RecoServingData.Vec((0, 1)), ProfileHash = hash };
        var home = await cache.GetOrComputeAsync(tenantId, profile, "home", SessionComputeMode.WarmUp, Ct);
        home.Outcome.ShouldBe(SessionLookupOutcome.Hit);
        home.List.Items.Select(i => i.Sku).ShouldBe(["A", "B", "C"]);
        home.List.Items[0].Reason.ShouldBe(ExplanationTemplates.Similar);

        // A new session within the TTL finds fresh entries: no engine run.
        await PublishAsync(new SessionStarted(tenantId, guestId, "s-2", DateTimeOffset.UtcNow));
        (await _probe.WaitAsync(guestId, 2)).ShouldBe(("fresh", 0, 3));
        _ai.Embeddings.CallCount.ShouldBe(0);
    }

    [Fact]
    public async Task A_guest_without_a_profile_gets_no_cache_entries()
    {
        var tenantId = await _data.TenantAsync("cold");
        var guestId = await _data.GuestAsync(tenantId, "browser-cold");
        await _data.ProductAsync(tenantId, "A", RecoServingData.Vec((0, 1)));

        await PublishAsync(new SessionStarted(tenantId, guestId, "s-1", DateTimeOffset.UtcNow));

        (await _probe.WaitAsync(guestId, 1)).Outcome.ShouldBe("no_profile");
        (await _data.CacheKeysOfAsync(tenantId, guestId)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_changed_profile_misses_the_old_entries()
    {
        var tenantId = await _data.TenantAsync("changed");
        var guestId = await _data.GuestAsync(tenantId, "browser-changed");
        await _data.ProductAsync(tenantId, "A", RecoServingData.Vec((0, 1)));
        await _data.ProfileAsync(tenantId, guestId, RecoServingData.Vec((0, 1)));
        await PublishAsync(new SessionStarted(tenantId, guestId, "s-1", DateTimeOffset.UtcNow));
        await _probe.WaitAsync(guestId, 1);

        await _data.ExecuteAsync("UPDATE guest_profile SET profile_hash = 'profile-v2' WHERE guest_id = $1", guestId);
        await PublishAsync(new SessionStarted(tenantId, guestId, "s-2", DateTimeOffset.UtcNow));

        (await _probe.WaitAsync(guestId, 2)).ShouldBe(("computed", 3, 0));
        (await WaitForKeysAsync(tenantId, guestId, 6)).Count(k => k.EndsWith(":profile-v2", StringComparison.Ordinal)).ShouldBe(3);
    }

    private async Task PublishAsync(SessionStarted message)
    {
        await using var scope = PostgresFixture.CreateScope(_host.Services, message.TenantId);
        await scope.ServiceProvider.GetRequiredService<MemorithDbContext>().Database.BeginTransactionAsync(Ct);
        await scope.ServiceProvider.GetRequiredService<IMessagePublisher>().PublishAsync(message);
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(Ct);
    }

    /// <summary>HybridCache writes L2 after the value is returned, so poll briefly.</summary>
    private async Task<IReadOnlyList<string>> WaitForKeysAsync(Guid tenantId, Guid guestId, int count)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (true)
        {
            var keys = await _data.CacheKeysOfAsync(tenantId, guestId);
            if (keys.Count >= count || DateTime.UtcNow > deadline)
            {
                return keys;
            }

            await Task.Delay(50, Ct);
        }
    }
}
