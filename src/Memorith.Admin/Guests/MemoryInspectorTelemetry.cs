using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Memorith.Admin.Guests;

/// <summary>
/// Spans and metrics of the Memory Inspector (T4d.7). Each opening of a guest is a span; polls, every ~2 s per open
/// inspector, are counted and timed but get no span of their own. The meter comes from <see cref="IMeterFactory"/>;
/// ServiceDefaults subscribes to <c>Memorith.*</c>.
/// </summary>
public sealed class MemoryInspectorTelemetry
{
    public const string Name = "Memorith.Admin.Inspector";

    /// <summary>Guests opened, by mode (guest, latest, reference); each opening writes one access-log row.</summary>
    public const string OpeningsInstrument = "memorith.admin.inspector.openings";

    /// <summary>Polls by outcome: changed, unchanged, switched (another guest opened), waiting (no guest yet), failed.</summary>
    public const string PollsInstrument = "memorith.admin.inspector.polls";

    public const string PollDurationInstrument = "memorith.admin.inspector.poll.duration";

    internal static readonly ActivitySource ActivitySource = new(Name);

    private readonly Counter<long> _openings;
    private readonly Counter<long> _polls;
    private readonly Histogram<double> _pollDuration;

    public MemoryInspectorTelemetry(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(Name);
        _openings = meter.CreateCounter<long>(OpeningsInstrument, unit: "{opening}", description: "Guests opened in the Memory Inspector, by mode.");
        _polls = meter.CreateCounter<long>(PollsInstrument, unit: "{poll}", description: "Memory Inspector polls, by outcome.");
        _pollDuration = meter.CreateHistogram<double>(PollDurationInstrument, unit: "s", description: "Time one Memory Inspector poll took.");
    }

    internal void RecordOpening(string mode) => _openings.Add(1, new KeyValuePair<string, object?>("mode", mode));

    internal void RecordPoll(string outcome, TimeSpan elapsed)
    {
        var tag = new KeyValuePair<string, object?>("outcome", outcome);
        _polls.Add(1, tag);
        _pollDuration.Record(elapsed.TotalSeconds, tag);
    }
}
