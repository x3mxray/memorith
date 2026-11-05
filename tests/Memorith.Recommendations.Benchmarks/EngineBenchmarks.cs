using BenchmarkDotNet.Attributes;
using Memorith.Core.Recommendations;
using Memorith.TestKit.Recommendations;
using static Memorith.TestKit.Recommendations.RecommendationTestData;

namespace Memorith.Recommendations.Benchmarks;

/// <summary>
/// The engine without I/O on 200 merged candidates (T3.2 acceptance: under 5 ms). Candidates come from a seeded
/// synthetic catalog with 512-dimension embeddings and a realistic profile: exclusions on brand and a filterable
/// attribute, a budget, sizes, already-bought SKUs, fact and behaviour affinities, and boost rules.
/// </summary>
[MemoryDiagnoser]
public class EngineBenchmarks
{
    private const int Candidates = 200;

    private RecommendationRequest _request = null!;
    private RecommendationSettings _settings = null!;
    private IReadOnlyList<Candidate>[] _lists = null!;
    private List<Candidate> _merged = null!;
    private List<Candidate> _mergedWithEmbeddings = null!;
    private RecommendationEngine _engine = null!;

    [GlobalSetup]
    public void Setup()
    {
        var catalog = Synthetic(count: 1000, dimensions: 512, seed: 7);
        var products = catalog.Products;
        var random = new Random(11);

        // Vector 0..119, co-purchase 100..149, popular 140..199: three overlapping lists, 200 distinct products.
        IReadOnlyList<Candidate> vector =
        [
            .. Enumerable.Range(0, 120).Select(i => Candidate(
                products[i].Product, CandidateSource.Vector, similarity: Memorith.Core.Recommendations.Scorer.Cosine(catalog.ProfileEmbedding, products[i].Embedding))),
        ];
        IReadOnlyList<Candidate> coPurchase =
        [
            .. Enumerable.Range(100, 50).Select(i => Candidate(
                products[i].Product, CandidateSource.CoPurchase, coPurchase: random.NextDouble(), anchor: new ProductRef("SKU-00999", "Context product"))),
        ];
        IReadOnlyList<Candidate> popular =
        [
            .. Enumerable.Range(140, 60).Select(i => Candidate(products[i].Product, CandidateSource.Popular, popularity: random.Next(1, 1000))),
        ];
        _lists = [vector, coPurchase, popular];
        _merged = CandidateMerger.Merge(_lists);
        if (_merged.Count != Candidates)
        {
            throw new InvalidOperationException($"Expected {Candidates} merged candidates, got {_merged.Count}.");
        }

        // Same candidates, but the engine computes the cosine itself from 512-dimension embeddings.
        var embeddings = products.Take(Candidates).ToDictionary(p => p.Product.Id, p => p.Embedding);
        _mergedWithEmbeddings = [.. _merged.Select(c => c with { VectorSimilarity = null, Embedding = embeddings[c.Product.Id] })];

        var profile = Profile(
            new ProfileFilters
            {
                Exclusions = [new Exclusion("brand", "Halo"), new Exclusion("material", "Leather")],
                Budget = new Budget(null, 250, "USD"),
                Sizes = [new SizePreference("50ml"), new SizePreference("100ml")],
                AlreadyBought = [.. Enumerable.Range(0, 20).Select(i => products[i * 7].Product.Sku)],
            },
            [
                new Affinity("brand", "Aurel", 0.8),
                new Affinity("brand", "Ember", 0.5),
                new Affinity("brand", "Fjord", 0.3),
                new Affinity("category", "Eau de Parfum", 0.7),
                new Affinity("category", "Gift Sets", 0.4),
                new Affinity("olfactoryFamily", "Ambery", 0.9, AffinityOrigin.Fact, "ambery fragrances"),
                new Affinity("olfactoryFamily", "Woody", 0.6, AffinityOrigin.Fact),
                new Affinity("priceBand", "50-100", 0.5),
            ],
            catalog.ProfileEmbedding);

        _settings = RecommendationSettings.Default with
        {
            FilterableAttributes = ["material", "olfactoryFamily"],
            ConsumableCategories = ["Body"],
            Boosts = [new BoostRule("brand", "Gala", 0.5), new BoostRule("category", "Candles", -0.3)],
        };
        _request = Request(profile, slot: "home", limit: 12, contextSku: "SKU-00999", settings: _settings);
        _engine = new RecommendationEngine(
            [
                new InMemoryCandidateProvider("vector", CandidateSource.Vector, vector),
                new InMemoryCandidateProvider("co-purchase", CandidateSource.CoPurchase, coPurchase),
                new InMemoryCandidateProvider("popular", CandidateSource.Popular, popular),
            ],
            new FixedSettingsProvider(_settings));
    }

    /// <summary>Hard filters, scoring, ranking and explanations over 200 merged candidates.</summary>
    [Benchmark(Baseline = true)]
    public RankedCandidates Pipeline200() => RecommendationPipeline.Rank(_request, _merged, _settings, Now, take: 12);

    /// <summary>As <see cref="Pipeline200"/>, with the engine computing 200 cosines over 512 dimensions.</summary>
    [Benchmark]
    public RankedCandidates Pipeline200WithCosine() => RecommendationPipeline.Rank(_request, _mergedWithEmbeddings, _settings, Now, take: 12);

    /// <summary>Merging the three providers' lists (230 entries) into 200 candidates.</summary>
    [Benchmark]
    public List<Candidate> Merge200() => CandidateMerger.Merge(_lists);

    /// <summary>The whole engine with in-memory providers: provider calls, merge, pipeline, telemetry.</summary>
    [Benchmark]
    public Task<RecommendationResult> Engine200() => _engine.RecommendAsync(_request);
}
