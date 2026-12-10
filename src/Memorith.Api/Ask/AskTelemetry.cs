using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Memorith.Api.Ask;

/// <summary>
/// Spans and metrics of <c>POST /v1/ask</c>. They never carry the question. The meter comes from
/// <see cref="IMeterFactory"/>, so each host gets its own instruments; ServiceDefaults subscribes to <c>Memorith.*</c>.
/// Token and cost metrics of the model call are the AI pipeline's (<c>memorith.ai.*</c>, role <c>Ask</c>).
/// </summary>
public sealed class AskTelemetry
{
    public const string Name = "Memorith.Ask";

    /// <summary>Questions by outcome: tags <c>outcome</c> (answered, fallback, invalid), <c>reason</c> and <c>covered</c>.</summary>
    public const string QuestionsInstrument = "memorith.ask.questions";

    /// <summary>How long the model took to answer.</summary>
    public const string AnswerDurationInstrument = "memorith.ask.answer.duration";

    internal static readonly ActivitySource ActivitySource = new(Name);

    private readonly Counter<long> _questions;
    private readonly Histogram<double> _answerDuration;

    public AskTelemetry(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(Name);
        _questions = meter.CreateCounter<long>(QuestionsInstrument, unit: "{question}", description: "Ask questions, by outcome and reason.");
        _answerDuration = meter.CreateHistogram<double>(AnswerDurationInstrument, unit: "s", description: "Time the Ask model took to answer.");
    }

    internal void Record(Activity? activity, string outcome, string? reason = null, bool? covered = null)
    {
        activity?.SetTag("memorith.ask.outcome", outcome);
        if (reason is not null)
        {
            activity?.SetTag("memorith.ask.reason", reason);
        }

        if (covered is not null)
        {
            activity?.SetTag("memorith.ask.covered", covered);
        }

        _questions.Add(
            1,
            new KeyValuePair<string, object?>("outcome", outcome),
            new KeyValuePair<string, object?>("reason", reason),
            new KeyValuePair<string, object?>("covered", covered));
    }

    internal void RecordAnswerDuration(TimeSpan elapsed) => _answerDuration.Record(elapsed.TotalSeconds);
}
