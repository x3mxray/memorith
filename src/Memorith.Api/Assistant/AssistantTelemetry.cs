using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Memorith.Api.Assistant;

/// <summary>
/// Spans and metrics of the conversation path. The meter comes from <see cref="IMeterFactory"/>, so each host
/// (and each test host) gets its own instruments. ServiceDefaults subscribes to <c>Memorith.*</c>. Token and cost
/// metrics of the model call itself are the AI pipeline's (<c>memorith.ai.*</c>, role <c>Assistant</c>).
/// </summary>
public sealed class AssistantTelemetry
{
    public const string Name = "Memorith.Assistant";

    /// <summary>Turns by outcome: tags <c>outcome</c> (answered, fallback, duplicate, dropped, invalid) and <c>reason</c>.</summary>
    public const string TurnsInstrument = "memorith.assistant.turns";

    /// <summary>How long the model took to answer (answered and fallback turns that called it).</summary>
    public const string ReplyDurationInstrument = "memorith.assistant.reply.duration";

    internal static readonly ActivitySource ActivitySource = new(Name);

    private readonly Counter<long> _turns;
    private readonly Histogram<double> _replyDuration;

    public AssistantTelemetry(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(Name);
        _turns = meter.CreateCounter<long>(TurnsInstrument, unit: "{turn}", description: "Assistant turns, by outcome and reason.");
        _replyDuration = meter.CreateHistogram<double>(ReplyDurationInstrument, unit: "s", description: "Time the Assistant model took to answer.");
    }

    internal void Record(Activity? activity, string outcome, string? reason = null)
    {
        activity?.SetTag("memorith.assistant.outcome", outcome);
        if (reason is not null)
        {
            activity?.SetTag("memorith.assistant.reason", reason);
        }

        _turns.Add(1, new KeyValuePair<string, object?>("outcome", outcome), new KeyValuePair<string, object?>("reason", reason));
    }

    internal void RecordReplyDuration(TimeSpan elapsed) => _replyDuration.Record(elapsed.TotalSeconds);
}
