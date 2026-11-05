using Memorith.Core.Recommendations;
using Memorith.TestKit;
using Memorith.TestKit.Recommendations;
using Shouldly;
using static Memorith.TestKit.Recommendations.RecommendationTestData;

namespace Memorith.Core.Tests.Recommendations;

public class RecommendationEngineTests
{
    private static RecommendationEngine Engine(
        IEnumerable<ICandidateProvider> providers,
        RecommendationSettings? settings = null,
        IRecommendationReranker? reranker = null) =>
        new(providers, new FixedSettingsProvider(settings ?? RecommendationSettings.Default), reranker, new FakeClock(Now));

    [Fact]
    public async Task Runs_providers_merges_filters_scores_and_explains()
    {
        var catalog = Synthetic(300, dimensions: 32);
        var products = catalog.Products.Select(p => p.Product).ToList();
        var vector = new InMemoryVectorCandidateProvider(catalog.Products);
        var coPurchase = new InMemoryCoPurchaseCandidateProvider(products, [("SKU-00001", "SKU-00002", 0.5), ("SKU-00001", "SKU-00003", 0.2)]);
        var popular = new InMemoryPopularCandidateProvider(CandidateSource.Popular, products.Select((p, i) => (p, (double)(300 - i))));
        var profile = Profile(
            new ProfileFilters
            {
                Budget = new Budget(null, 150),
                Exclusions = [new Exclusion("material", "Leather")],
                AlreadyBought = ["SKU-00001"],
            },
            [new Affinity("brand", "Aurel", 0.7), new Affinity("olfactoryFamily", "Woody", 0.6, AffinityOrigin.Fact, "woody scents")],
            catalog.ProfileEmbedding);
        var settings = RecommendationSettings.Default with { FilterableAttributes = ["material", "olfactoryFamily"] };

        var result = await Engine([vector, coPurchase, popular], settings)
            .RecommendAsync(Request(profile, slot: "pdp", limit: 12, contextSku: "SKU-00001"), TestContext.Current.CancellationToken);

        result.Items.Count.ShouldBe(12);
        result.Items.Select(i => i.Rank).ShouldBe(Enumerable.Range(1, 12));
        result.Items.Select(i => i.Score.Total).ShouldBeInOrder(SortDirection.Descending);
        result.CandidateCount.ShouldBeLessThanOrEqualTo(120 + 40 + 20);
        (result.EligibleCount + result.FilteredOut.Count).ShouldBe(result.CandidateCount);
        result.Items.ShouldAllBe(i => i.Product.EffectivePrice <= 150 && i.Product.IsAvailable());
        result.Items.ShouldAllBe(i => i.Product.Sku != "SKU-00001");
        result.Items.ShouldAllBe(i => !i.Product.AttributeValues("material").Contains("Leather"));
        result.Items.ShouldAllBe(i => i.Explanation.Text.Length > 0);
        result.FilteredOut.ShouldContain(f => f.Reason.Code == FilterReasonCode.OverBudget);
        result.FilteredOut.ShouldContain(f => f.Reason.Code == FilterReasonCode.Excluded);
        result.ProviderFailures.ShouldBeEmpty();
        result.Rerank.Status.ShouldBe(RerankStatus.NotRequested);
        result.Settings.ShouldBe(settings);
        result.ProfileHash.ShouldBe("profile-hash");
        result.Timings.Total.ShouldBeGreaterThan(TimeSpan.Zero);
    }

    [Fact]
    public async Task Providers_get_their_own_limit_and_the_request_context()
    {
        var provider = new InMemoryCandidateProvider("p", CandidateSource.Category, []);
        var skipped = new InMemoryCandidateProvider("off", CandidateSource.Popular, []);
        var settings = RecommendationSettings.Default with { Candidates = CandidateLimits.Default with { Category = 7, Popular = 0 } };

        await Engine([provider, skipped], settings).RecommendAsync(Request(contextSku: "CTX"), TestContext.Current.CancellationToken);

        var query = provider.Queries.ShouldHaveSingleItem();
        query.Limit.ShouldBe(7);
        query.TenantId.ShouldBe(TenantId);
        query.ContextSku.ShouldBe("CTX");
        query.Slot.ShouldBe("home");
        skipped.Queries.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_failing_provider_is_reported_and_the_others_still_serve()
    {
        var broken = new InMemoryCandidateProvider("vector-db", CandidateSource.Vector, []) { Throw = new InvalidOperationException("database is down") };
        var popular = new InMemoryCandidateProvider("popular", CandidateSource.Popular, [Candidate(Product("A"), CandidateSource.Popular, popularity: 1)]);

        var result = await Engine([broken, popular]).RecommendAsync(Request(), TestContext.Current.CancellationToken);

        result.Items.ShouldHaveSingleItem().Product.Sku.ShouldBe("A");
        result.ProviderFailures.ShouldBe([new CandidateProviderFailure("vector-db", "database is down")]);
    }

    [Fact]
    public async Task Cancellation_is_not_swallowed()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var provider = new InMemoryCandidateProvider("p", CandidateSource.Vector, []) { Throw = new OperationCanceledException(cts.Token) };

        await Should.ThrowAsync<OperationCanceledException>(() => Engine([provider]).RecommendAsync(Request(), cts.Token));
    }

    [Fact]
    public async Task Products_of_another_tenant_never_come_through()
    {
        var leak = new InMemoryCandidateProvider("leaky", CandidateSource.Vector,
            [Candidate(Product("OTHER", tenantId: Guid.NewGuid()), similarity: 1), Candidate(Product("MINE"), similarity: 0.1)]);

        var result = await Engine([leak]).RecommendAsync(Request(), TestContext.Current.CancellationToken);

        result.Items.ShouldHaveSingleItem().Product.Sku.ShouldBe("MINE");
        result.FilteredOut.ShouldHaveSingleItem().Reason.Code.ShouldBe(FilterReasonCode.OtherTenant);
    }

    [Fact]
    public async Task A_guest_without_a_profile_gets_popular_items()
    {
        var popular = new InMemoryCandidateProvider("popular", CandidateSource.Popular,
            [Candidate(Product("A"), CandidateSource.Popular, popularity: 5), Candidate(Product("B"), CandidateSource.Popular, popularity: 50)]);

        var result = await Engine([popular]).RecommendAsync(Request(profile: null), TestContext.Current.CancellationToken);

        result.Items.Select(i => i.Product.Sku).ShouldBe(["B", "A"]);
        result.Items[0].Explanation.TemplateKey.ShouldBe(ExplanationTemplates.Popular);
        result.ProfileHash.ShouldBeNull();
    }

    [Fact]
    public async Task Request_settings_override_the_configured_ones()
    {
        Candidate[] candidates = [Candidate(Product("A"), similarity: 1), Candidate(Product("B"), CandidateSource.Popular, popularity: 1)];
        var engine = Engine([new InMemoryCandidateProvider("p", CandidateSource.Vector, candidates)]);
        var popularOnly = RecommendationSettings.Default with { Weights = new ScoringWeights(0, 0, 0, 0, 1, 0) };

        var configured = await engine.RecommendAsync(Request(), TestContext.Current.CancellationToken);
        var overridden = await engine.RecommendAsync(Request(settings: popularOnly), TestContext.Current.CancellationToken);

        configured.Items[0].Product.Sku.ShouldBe("A");
        overridden.Items[0].Product.Sku.ShouldBe("B");
        overridden.Settings.ShouldBe(popularOnly);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(51)]
    public async Task Limit_must_be_within_range(int limit)
    {
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => Engine([]).RecommendAsync(Request(limit: limit), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task No_candidates_gives_an_empty_result()
    {
        var result = await Engine([]).RecommendAsync(Request(), TestContext.Current.CancellationToken);

        result.Items.ShouldBeEmpty();
        result.CandidateCount.ShouldBe(0);
    }

    private static InMemoryCandidateProvider Ranked(int count) => new(
        "p",
        CandidateSource.Vector,
        Enumerable.Range(0, count).Select(i => Candidate(Product($"P{i}"), similarity: 1 - (i * 0.01))));

    [Fact]
    public async Task Rerank_is_not_called_unless_the_slot_opts_in()
    {
        var reranker = new RecordingReranker(ids => ids.Reverse());

        var result = await Engine([Ranked(5)], reranker: reranker).RecommendAsync(Request(limit: 3), TestContext.Current.CancellationToken);

        result.Rerank.Status.ShouldBe(RerankStatus.NotRequested);
        reranker.Calls.ShouldBe(0);
        result.Timings.Rerank.ShouldBe(TimeSpan.Zero);
    }

    [Fact]
    public async Task Rerank_reorders_the_top_n_and_then_cuts_to_the_limit()
    {
        var reranker = new RecordingReranker(ids => ids.Reverse());
        var settings = RecommendationSettings.Default with { Rerank = new RerankSettings(true, 4) };

        var result = await Engine([Ranked(10)], settings, reranker).RecommendAsync(Request(limit: 3), TestContext.Current.CancellationToken);

        reranker.LastRequest.ShouldNotBeNull().Items.Select(i => i.Product.Sku).ShouldBe(["P0", "P1", "P2", "P3"]);
        result.Rerank.Status.ShouldBe(RerankStatus.Applied);
        result.Rerank.Result.ShouldNotBeNull().Model.ShouldBe("fake-rerank");
        result.Items.Select(i => i.Product.Sku).ShouldBe(["P3", "P2", "P1"]);
        result.Items.Select(i => i.Rank).ShouldBe([1, 2, 3]);
        result.Items.Select(i => i.EngineRank).ShouldBe([4, 3, 2]);
    }

    [Fact]
    public async Task Rerank_keeps_engine_order_for_ids_it_leaves_out_or_invents()
    {
        var reranker = new RecordingReranker(ids => [ids.Last(), Guid.NewGuid(), ids.Last()]);
        var settings = RecommendationSettings.Default with { Rerank = new RerankSettings(true, 4) };

        var result = await Engine([Ranked(4)], settings, reranker).RecommendAsync(Request(limit: 4), TestContext.Current.CancellationToken);

        result.Items.Select(i => i.Product.Sku).ShouldBe(["P3", "P0", "P1", "P2"]);
    }

    [Fact]
    public async Task Rerank_failure_or_decline_keeps_engine_order()
    {
        var settings = RecommendationSettings.Default with { Rerank = new RerankSettings(true, 4) };
        var failing = new RecordingReranker(_ => throw new TimeoutException("too slow"));
        var declining = new RecordingReranker(_ => null);

        var failed = await Engine([Ranked(5)], settings, failing).RecommendAsync(Request(limit: 3), TestContext.Current.CancellationToken);
        var declined = await Engine([Ranked(5)], settings, declining).RecommendAsync(Request(limit: 3), TestContext.Current.CancellationToken);
        var unavailable = await Engine([Ranked(5)], settings).RecommendAsync(Request(limit: 3), TestContext.Current.CancellationToken);

        failed.Rerank.ShouldBe(new RerankOutcome(RerankStatus.Failed, Error: "too slow"));
        declined.Rerank.Status.ShouldBe(RerankStatus.Declined);
        unavailable.Rerank.Status.ShouldBe(RerankStatus.Unavailable);
        foreach (var result in new[] { failed, declined, unavailable })
        {
            result.Items.Select(i => i.Product.Sku).ShouldBe(["P0", "P1", "P2"]);
        }
    }

    [Fact]
    public async Task The_request_can_turn_rerank_on_or_off()
    {
        var reranker = new RecordingReranker(ids => ids.Reverse());
        var on = RecommendationSettings.Default with { Rerank = new RerankSettings(true, 4) };

        var forcedOff = await Engine([Ranked(5)], on, reranker).RecommendAsync(Request(limit: 3) with { Rerank = false }, TestContext.Current.CancellationToken);
        var forcedOn = await Engine([Ranked(5)], reranker: reranker).RecommendAsync(Request(limit: 3) with { Rerank = true }, TestContext.Current.CancellationToken);

        forcedOff.Rerank.Status.ShouldBe(RerankStatus.NotRequested);
        forcedOn.Rerank.Status.ShouldBe(RerankStatus.Applied);
        reranker.Calls.ShouldBe(1);
    }

    private sealed class RecordingReranker(Func<IReadOnlyList<Guid>, IEnumerable<Guid>?> order) : IRecommendationReranker
    {
        public int Calls { get; private set; }

        public RerankRequest? LastRequest { get; private set; }

        public ValueTask<RerankResult?> RerankAsync(RerankRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            LastRequest = request;
            var ids = order([.. request.Items.Select(i => i.Product.Id)]);
            return ValueTask.FromResult(ids is null ? null : new RerankResult([.. ids]) { Model = "fake-rerank" });
        }
    }
}

internal static class ProductSnapshotTestExtensions
{
    public static bool IsAvailable(this ProductSnapshot product) => product.IsActive != false && product.InStock != false && product.RemovedAt is null;
}
