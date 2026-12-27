using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using Memorith.Core.Ai;
using Memorith.Core.Verticals;
using Memorith.Infrastructure.Ai;
using Memorith.Infrastructure.Ingestion;
using Memorith.Infrastructure.Verticals;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Memorith.Evaluation.Extraction;

/// <summary>
/// <c>extraction --model X [--pack retail|travel] [--holdout]</c>: runs a vertical pack's golden set through the
/// production extraction path with real models and reports precision, recall, F1, tokens, cost and latency. The
/// prompt is the pack's own (<c>extraction.v3</c> + its fragment) unless <c>--prompt</c> names another. Never runs in CI.
/// </summary>
internal static class ExtractionCommand
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static async Task<int> RunAsync(IConfiguration configuration, string[] args, CancellationToken cancellationToken)
    {
        var model = Option(args, "--model") ?? configuration["Ai:Roles:Extraction:Model"] ?? "gpt-6-luna";
        var consolidationModel = Option(args, "--consolidation-model") ?? model;
        var packName = Option(args, "--pack") ?? VerticalOptions.DefaultPack;
        var holdout = args.Any(a => string.Equals(a, "--holdout", StringComparison.OrdinalIgnoreCase));
        VerticalPack pack;
        try
        {
            // The built-in pack plus any Vertical:Packs:{pack}:... overrides from configuration (e.g. ExtractionPrompt).
            pack = new VerticalPackLoader(configuration).Load(packName);
        }
        catch (VerticalPackException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }

        var prompt = Option(args, "--prompt") ?? pack.ExtractionPrompt;
        var promptLabel = PromptLibrary.Describe(prompt, pack.PromptFragment);
        var filter = Option(args, "--cases");
        var directory = Option(args, "--golden") ?? GoldenSet.DirectoryFor(pack.Name, holdout);
        var verbose = args.Any(a => string.Equals(a, "--verbose", StringComparison.OrdinalIgnoreCase));
        if (!int.TryParse(Option(args, "--concurrency") ?? "4", CultureInfo.InvariantCulture, out var concurrency) || concurrency < 1)
        {
            Console.Error.WriteLine("--concurrency must be a positive integer.");
            return 2;
        }

        try
        {
            _ = PromptLibrary.Compose(prompt, pack.PromptFragment);
        }
        catch (InvalidOperationException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }

        IReadOnlyList<GoldenCase> cases;
        try
        {
            cases = GoldenSet.Load(directory, filter);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            Console.Error.WriteLine($"Golden set: {ex.Message}");
            return 2;
        }

        if (cases.Count == 0)
        {
            Console.Error.WriteLine($"No case matches '{filter}'.");
            return 2;
        }

        // The model under test replaces the configured one for the chat roles; everything else (reasoning effort,
        // output cap, provider, embedding role) stays as configured.
        var effective = new ConfigurationBuilder()
            .AddConfiguration(configuration)
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Ai:Roles:Extraction:Model"] = model,
                ["Ai:Roles:Consolidation:Model"] = consolidationModel,
            })
            .Build();

        var services = new ServiceCollection()
            .AddLogging(b => b.AddSimpleConsole().SetMinimumLevel(LogLevel.Warning))
            .AddMetrics()
            .AddMemorithAi(effective);
        await using var provider = services.BuildServiceProvider();

        try
        {
            var roles = new MeteredRoleResolver(provider.GetRequiredService<IAiRoleResolver>());
            var calculator = provider.GetRequiredService<AiCostCalculator>();
            var options = effective.GetSection(ExtractionOptions.SectionName).Get<ExtractionOptions>() ?? new ExtractionOptions();
            var runner = new ExtractionCaseRunner(roles, options, provider.GetRequiredService<IMeterFactory>(), pack, prompt);
            var extraction = roles.Describe(AiRole.Extraction);
            Console.WriteLine(Inv($"Running {cases.Count} cases from {directory}: {extraction.Provider}/{extraction.Model}, pack {pack}, prompt {promptLabel}, concurrency {concurrency}"));

            var startedAt = DateTimeOffset.UtcNow;
            var results = new CaseResult[cases.Count];
            var done = 0;
            await Parallel.ForEachAsync(
                Enumerable.Range(0, cases.Count),
                new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = cancellationToken },
                async (i, ct) =>
                {
                    results[i] = await RunCaseAsync(runner, calculator, cases[i], ct).ConfigureAwait(false);
                    var n = Interlocked.Increment(ref done);
                    if (n % 10 == 0 || n == cases.Count)
                    {
                        Console.WriteLine(Inv($"  {n}/{cases.Count}"));
                    }
                }).ConfigureAwait(false);

            Console.WriteLine();
            Console.WriteLine(ExtractionReport.Text(model, consolidationModel, promptLabel, results));
            if (verbose)
            {
                Console.WriteLine("Cases that were not perfect:");
                Console.WriteLine(ExtractionReport.Failures(results));
            }

            var output = Option(args, "--out") ?? DefaultOutputDirectory();
            Directory.CreateDirectory(output);
            var set = holdout ? $"{pack.Name}-holdout" : pack.Name;
            var file = Path.Combine(output, Inv($"extraction-{startedAt:yyyyMMdd-HHmm}-{set}-{model}-{promptLabel}.json"));
            var document = ExtractionReport.Document(model, consolidationModel, promptLabel, startedAt, results, new
            {
                pack = pack.ToString(),
                goldenSet = set,
                options.MinConfidence,
                options.MaxCandidatesPerBatch,
                options.DuplicateSimilarity,
                options.AmbiguousSimilarity,
                options.SimilarFacts,
                options.MaxContextFacts,
                reasoningEffort = effective["Ai:Roles:Extraction:ReasoningEffort"],
                maxOutputTokens = effective["Ai:Roles:Extraction:MaxOutputTokens"],
                embedding = roles.Describe(AiRole.Embedding).Model,
                filter,
            });
            await File.WriteAllTextAsync(file, JsonSerializer.Serialize(document, Json) + "\n", cancellationToken).ConfigureAwait(false);
            Console.WriteLine($"Result: {file}");
            return 0;
        }
        catch (AiConfigurationException ex)
        {
            Console.Error.WriteLine($"Configuration error: {ex.Message}");
            return 1;
        }
        catch (OptionsValidationException ex)
        {
            Console.Error.WriteLine($"Invalid Ai configuration: {string.Join(" ", ex.Failures)}");
            return 1;
        }
    }

    /// <summary>One case: its own call log, the run, the score and the cost of its billable calls.</summary>
    internal static async Task<CaseResult> RunCaseAsync(ExtractionCaseRunner runner, AiCostCalculator? calculator, GoldenCase golden, CancellationToken ct)
    {
        var log = new CallLog().Activate();
        CaseOutcome outcome;
        try
        {
            outcome = await runner.RunAsync(golden, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // A failed batch scores as "nothing extracted": its expected facts count as misses.
            outcome = new CaseOutcome([], [], [], new Dictionary<string, int>(), [], 0, $"{ex.GetType().Name}: {ex.Message}");
        }

        var calls = log.Calls;
        var cost = calls.Where(c => !c.Setup).Sum(c => calculator?.Estimate(c.Model, Usage(c)) ?? 0m);
        var score = ExtractionScorer.Score(golden, outcome.Added, outcome.RemovedIds);
        return new CaseResult(golden, outcome, score, calls, cost);
    }

    private static UsageDetails Usage(CallRecord c) => new()
    {
        InputTokenCount = c.InputTokens,
        CachedInputTokenCount = c.CachedInputTokens,
        OutputTokenCount = c.OutputTokens,
        ReasoningTokenCount = c.ReasoningTokens,
        TotalTokenCount = c.InputTokens + c.OutputTokens,
    };

    /// <summary><c>docs/evaluation/results</c> when run from the repository root, otherwise <c>./evaluation-results</c>.</summary>
    private static string DefaultOutputDirectory() =>
        Directory.Exists(Path.Combine("docs", "evaluation")) || Directory.Exists("docs")
            ? Path.Combine("docs", "evaluation", "results")
            : "evaluation-results";

    private static string? Option(string[] args, string name)
    {
        var index = Array.FindIndex(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    private static string Inv(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
}
