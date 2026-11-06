using Memorith.Core.Recommendations;
using Memorith.Infrastructure.Caching;
using Memorith.Infrastructure.Recommendations;
using Memorith.IntegrationTests.Caching;
using Memorith.IntegrationTests.Persistence;
using Memorith.TestKit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shouldly;

namespace Memorith.IntegrationTests.Recommendations;

/// <summary>
/// The session cache's own rules on the Postgres L2, on a fake clock and with a counting engine double: the sliding
/// TTL done by rewriting on a hit, <c>MaxAge</c>, and degraded runs not being cached.
/// </summary>
public sealed class RecommendationSessionCacheTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_hit_renews_the_TTL_only_after_RefreshAfter_and_MaxAge_forces_a_recompute()
    {
        var (services, connectionString, clock, engine) = await BuildAsync();
        await using var _ = services;
        var cache = services.GetRequiredService<RecommendationSessionCache>();
        var tenantId = Guid.NewGuid();
        var profile = new GuestProfile { GuestId = Guid.NewGuid(), ProfileHash = "h1" };
        var key = RecommendationSessionCache.Key(tenantId, profile.GuestId, "home", "h1");
        var t0 = clock.GetUtcNow();

        (await cache.GetOrComputeAsync(tenantId, profile, "home", SessionComputeMode.WarmUp, Ct)).Outcome.ShouldBe(SessionLookupOutcome.Computed);
        engine.Calls.ShouldBe(1);
        (await ExpiresAtAsync(connectionString, key)).ShouldNotBeNull().ShouldBe(t0 + TimeSpan.FromMinutes(30), TimeSpan.FromSeconds(1));

        // Within RefreshAfter (5 min): a plain hit, the L2 expiry stays.
        clock.Advance(TimeSpan.FromMinutes(2));
        (await cache.GetOrComputeAsync(tenantId, profile, "home", SessionComputeMode.Inline, Ct)).Outcome.ShouldBe(SessionLookupOutcome.Hit);
        (await ExpiresAtAsync(connectionString, key)).ShouldNotBeNull().ShouldBe(t0 + TimeSpan.FromMinutes(30), TimeSpan.FromSeconds(1));

        // After RefreshAfter: the hit writes the same list again with a fresh TTL (the sliding part).
        clock.Advance(TimeSpan.FromMinutes(4));
        var refreshed = await cache.GetOrComputeAsync(tenantId, profile, "home", SessionComputeMode.Inline, Ct);
        refreshed.Outcome.ShouldBe(SessionLookupOutcome.Hit);
        refreshed.List.ComputedAt.ShouldBe(t0);
        refreshed.List.TouchedAt.ShouldBe(t0 + TimeSpan.FromMinutes(6));
        (await ExpiresAtAsync(connectionString, key)).ShouldNotBeNull().ShouldBe(t0 + TimeSpan.FromMinutes(36), TimeSpan.FromSeconds(1));
        engine.Calls.ShouldBe(1);

        // Kept alive past MaxAge (1 h here): recomputed, however recently used.
        for (var i = 0; i < 12; i++)
        {
            clock.Advance(TimeSpan.FromMinutes(5));
            await cache.GetOrComputeAsync(tenantId, profile, "home", SessionComputeMode.Inline, Ct);
        }

        engine.Calls.ShouldBe(2);
    }

    [Fact]
    public async Task A_run_with_a_failed_provider_is_served_but_not_cached()
    {
        var (services, connectionString, _, engine) = await BuildAsync();
        await using var _ = services;
        var cache = services.GetRequiredService<RecommendationSessionCache>();
        var tenantId = Guid.NewGuid();
        var profile = new GuestProfile { GuestId = Guid.NewGuid(), ProfileHash = "h1" };
        engine.FailProviders = true;

        var first = await cache.GetOrComputeAsync(tenantId, profile, "home", SessionComputeMode.Inline, Ct);
        first.Outcome.ShouldBe(SessionLookupOutcome.Degraded);
        first.List.Items.ShouldHaveSingleItem().Sku.ShouldBe("A");

        engine.FailProviders = false;
        (await cache.GetOrComputeAsync(tenantId, profile, "home", SessionComputeMode.Inline, Ct)).Outcome.ShouldBe(SessionLookupOutcome.Computed);
        engine.Calls.ShouldBe(2);
        (await ExpiresAtAsync(connectionString, RecommendationSessionCache.Key(tenantId, profile.GuestId, "home", "h1"))).ShouldNotBeNull();
    }

    private async Task<(ServiceProvider Services, string ConnectionString, FakeClock Clock, CountingEngine Engine)> BuildAsync()
    {
        var connectionString = await CacheTestHost.CreateMigratedDatabaseAsync(postgres);
        var settings = new Dictionary<string, string?>(CacheTestHost.PostgresSettings(connectionString))
        {
            ["Recommendation:Session:Ttl"] = "00:30:00",
            ["Recommendation:Session:RefreshAfter"] = "00:05:00",
            ["Recommendation:Session:MaxAge"] = "01:00:00",
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var clock = new FakeClock(new DateTimeOffset(DateTimeOffset.UtcNow.Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, TimeSpan.Zero));
        var engine = new CountingEngine();
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConfiguration>(configuration)
            .AddSingleton<TimeProvider>(clock)
            .AddSingleton<IRecommendationEngine>(engine)
            .AddMemorithCaching(configuration)
            .AddMemorithRecommendations(configuration)
            .BuildServiceProvider();
        return (services, connectionString, clock, engine);
    }

    private static async Task<DateTimeOffset?> ExpiresAtAsync(string connectionString, string key)
    {
        // HybridCache writes L2 in the background after returning; poll briefly for the row.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (true)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand("SELECT expires_at FROM cache_entry WHERE key = $1", connection);
            command.Parameters.AddWithValue(key);
            if (await command.ExecuteScalarAsync(Ct) is DateTime at)
            {
                return new DateTimeOffset(at, TimeSpan.Zero);
            }

            if (DateTime.UtcNow > deadline)
            {
                return null;
            }

            await Task.Delay(50, Ct);
        }
    }

    private sealed class CountingEngine : IRecommendationEngine
    {
        public int Calls;

        public bool FailProviders { get; set; }

        public Task<RecommendationResult> RecommendAsync(RecommendationRequest request, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            var product = new ProductSnapshot { Id = Guid.NewGuid(), TenantId = request.TenantId, Sku = "A" };
            var explanation = new Explanation(ExplanationTemplates.Default, new Dictionary<string, string>(), null, "Recommended for you");
            return Task.FromResult(new RecommendationResult
            {
                TenantId = request.TenantId,
                Slot = request.Slot,
                Items = [new RecommendedItem(1, 1, product, CandidateSource.Vector, new ScoreBreakdown([], 0.5, null), explanation)],
                ProviderFailures = FailProviders ? [new CandidateProviderFailure("vector", "boom")] : [],
                Settings = RecommendationSettings.Default,
                Timings = new RecommendationTimings(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero),
            });
        }
    }
}
