using Memorith.Core.Behaviour;
using Memorith.Core.Ingestion;
using Memorith.Core.Signals;

namespace Memorith.Infrastructure.Ingestion;

/// <summary>The <c>Ingestion</c> configuration section (Ingestion Worker role).</summary>
public sealed class IngestionOptions
{
    public const string SectionName = "Ingestion";

    /// <summary>Whether this Workers process runs the Ingestion role (handlers and the batch timer).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>A guest inactive for longer than this starts a new session with the next signal (event time).</summary>
    public TimeSpan SessionInactivityGap { get; set; } = TimeSpan.FromMinutes(30);

    public BatchOptions Batch { get; set; } = new();

    public AggregateOptions Aggregates { get; set; } = new();

    internal BatchWindow Window => new(Batch.MaxSignals, Batch.MaxAge, SessionInactivityGap);
}

/// <summary><c>Ingestion:Batch</c>: the per-guest window of text signals.</summary>
public sealed class BatchOptions
{
    /// <summary>Close the batch after this many text signals.</summary>
    public int MaxSignals { get; set; } = 10;

    /// <summary>Close the batch this long after its first signal.</summary>
    public TimeSpan MaxAge { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>How often the batch timer looks for batches whose session ended or that reached <see cref="MaxAge"/>.</summary>
    public TimeSpan TimerInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Due batches handled per timer transaction.</summary>
    public int TimerBatchSize { get; set; } = 500;

    /// <summary>
    /// After the timer has published a due notice for a batch, it waits this long before publishing another one
    /// for the same batch (if the first was not handled yet).
    /// </summary>
    public TimeSpan TimerRetryDelay { get; set; } = TimeSpan.FromMinutes(1);
}

/// <summary><c>Ingestion:Aggregates</c>: behaviour scores (no LLM).</summary>
public sealed class AggregateOptions
{
    public DimensionOptions Brand { get; set; } = new() { HalfLife = TimeSpan.FromDays(30), Threshold = 5 };

    public DimensionOptions Category { get; set; } = new() { HalfLife = TimeSpan.FromDays(30), Threshold = 5 };

    public DimensionOptions Product { get; set; } = new() { HalfLife = TimeSpan.FromDays(7), Threshold = 4 };

    public DimensionOptions PriceBand { get; set; } = new() { HalfLife = TimeSpan.FromDays(60), Threshold = 6 };

    /// <summary>Upper bounds of the price bands, ascending, in the catalog currency.</summary>
    public IList<decimal> PriceBands { get; } = [];

    public SignalWeights Weights { get; set; } = new();

    internal static readonly decimal[] DefaultPriceBands = [25m, 50m, 100m, 250m];

    /// <summary>The configured bounds, or the defaults when none are configured.</summary>
    internal IReadOnlyList<decimal> EffectivePriceBands => PriceBands.Count > 0 ? [.. PriceBands] : DefaultPriceBands;

    internal DimensionOptions For(AffinityDimension dimension) => dimension switch
    {
        AffinityDimension.Brand => Brand,
        AffinityDimension.Category => Category,
        AffinityDimension.Product => Product,
        AffinityDimension.PriceBand => PriceBand,
        _ => throw new ArgumentOutOfRangeException(nameof(dimension), dimension, "Unknown dimension."),
    };
}

/// <summary>Decay and threshold of one dimension.</summary>
public sealed class DimensionOptions
{
    /// <summary>After one half-life an event counts half as much.</summary>
    public TimeSpan HalfLife { get; set; } = TimeSpan.FromDays(30);

    /// <summary>When a score rises through this value, <c>MemoryChanged</c> is published so the profile is updated.</summary>
    public double Threshold { get; set; } = 5;
}

/// <summary>How much one signal of each behaviour kind adds to the scores it touches.</summary>
public sealed class SignalWeights
{
    public double View { get; set; } = 1;

    public double Add { get; set; } = 3;

    public double Checkout { get; set; } = 2;

    public double Order { get; set; } = 5;

    public double Search { get; set; } = 0.5;

    internal double For(SignalKind kind) => kind switch
    {
        SignalKind.View => View,
        SignalKind.Add => Add,
        SignalKind.Checkout => Checkout,
        SignalKind.Order => Order,
        SignalKind.Search => Search,
        _ => 0,
    };
}

/// <summary>
/// The <c>Extraction</c> section: the extraction mode (read by ingestion) and the Extraction Worker role's settings
/// (architecture §4.3).
/// </summary>
public sealed class ExtractionOptions
{
    public const string SectionName = "Extraction";

    /// <summary><c>Eager</c> (default) or <c>OnReturn</c> (architecture §4.4).</summary>
    public ExtractionMode Mode { get; set; } = ExtractionMode.Eager;

    /// <summary>Whether this Workers process runs the Extraction role (the <c>ExtractionBatchReady</c> handler).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Candidates below this confidence are dropped before the write cycle.</summary>
    public double MinConfidence { get; set; } = 0.6;

    /// <summary>At most this many candidates per batch go to the write cycle (the rest are dropped, highest confidence kept).</summary>
    public int MaxCandidatesPerBatch { get; set; } = 20;

    /// <summary>Each signal's text is cut to this many characters before it goes into the prompt.</summary>
    public int MaxTextChars { get; set; } = 4000;

    /// <summary>The guest's active facts listed in the prompt (most recent first), so the model reuses their keys.</summary>
    public int MaxContextFacts { get; set; } = 30;

    /// <summary>Similar active facts looked up per candidate.</summary>
    public int SimilarFacts { get; set; } = 5;

    /// <summary>At or above this cosine similarity a candidate is a duplicate of an active fact (no change).</summary>
    public double DuplicateSimilarity { get; set; } = 0.95;

    /// <summary>At or above this similarity (below <see cref="DuplicateSimilarity"/>) the <c>Consolidation</c> role decides.</summary>
    public double AmbiguousSimilarity { get; set; } = 0.80;

    /// <summary>
    /// When the tenant's daily AI budget is used up, the batch is retried after this delay, again and again until
    /// the budget allows it (Wolverine scheduled retry); the batch and its signals stay pending meanwhile.
    /// </summary>
    public TimeSpan BudgetRetryDelay { get; set; } = TimeSpan.FromMinutes(15);
}
