using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Memorith.Infrastructure.Profiles;

/// <summary>
/// Spans and metrics of the profile builder (Recommendation role). Exported by ServiceDefaults through the
/// <c>Memorith.*</c> source and meter patterns. Embedding tokens and cost come from the AI pipeline (<c>Memorith.Ai</c>).
/// </summary>
public sealed class GuestProfileTelemetry
{
    /// <summary>Name of both the <see cref="Meter"/> and the <see cref="ActivitySource"/>.</summary>
    public const string SourceName = "Memorith.Profiles";

    /// <summary>
    /// Profile builds: tag <c>outcome</c> (built, unchanged, removed, empty, guest_inactive, no_consent) and
    /// <c>trigger</c> (the <c>MemoryChanged</c> source, or <c>refresh</c>).
    /// </summary>
    public const string BuildsInstrument = "memorith.profile.builds";

    /// <summary>Embedding decisions: tag <c>outcome</c> (embedded, reused, deferred, cleared).</summary>
    public const string EmbeddingsInstrument = "memorith.profile.embeddings";

    /// <summary>Deferred embeddings the timer found due and re-published.</summary>
    public const string RefreshesInstrument = "memorith.profile.refreshes_due";

    /// <summary>Duration of one build, in milliseconds.</summary>
    public const string DurationInstrument = "memorith.profile.build.duration";

    internal static readonly ActivitySource ActivitySource = new(SourceName);

    private readonly Counter<long> _builds;
    private readonly Counter<long> _embeddings;
    private readonly Counter<long> _refreshes;
    private readonly Histogram<double> _duration;

    public GuestProfileTelemetry(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(SourceName);
        _builds = meter.CreateCounter<long>(BuildsInstrument, unit: "{profile}", description: "Guest profile builds, by outcome and trigger.");
        _embeddings = meter.CreateCounter<long>(EmbeddingsInstrument, unit: "{profile}", description: "Profile embedding decisions: embedded, reused (text unchanged), deferred (AI budget) or cleared.");
        _refreshes = meter.CreateCounter<long>(RefreshesInstrument, unit: "{profile}", description: "Deferred profile embeddings published for a retry by the timer.");
        _duration = meter.CreateHistogram<double>(DurationInstrument, unit: "ms", description: "Duration of one guest profile build.");
    }

    internal void Build(string outcome, string trigger, double milliseconds)
    {
        _builds.Add(1, new KeyValuePair<string, object?>("outcome", outcome), new KeyValuePair<string, object?>("trigger", trigger));
        _duration.Record(milliseconds, new KeyValuePair<string, object?>("outcome", outcome));
    }

    internal void Embedding(string outcome) => _embeddings.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    internal void RefreshesDue(int count)
    {
        if (count > 0)
        {
            _refreshes.Add(count);
        }
    }
}
