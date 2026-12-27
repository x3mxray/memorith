using Microsoft.Extensions.AI;
using OpenAI.Chat;

// ChatReasoningEffortLevel is marked experimental (OPENAI001) in the OpenAI SDK; it is the only way to send
// reasoning_effort=minimal, and it is confined to this file.
#pragma warning disable OPENAI001

namespace Memorith.Infrastructure.Ai;

/// <summary>
/// Applies the role's <c>ReasoningEffort</c> to a request.
/// <para>
/// Microsoft.Extensions.AI 10.x has <see cref="ReasoningOptions.Effort"/> with None / Low / Medium / High /
/// ExtraHigh, but no <c>minimal</c>, and its <c>None</c> is sent as <c>"none"</c>, which the gpt-5 /
/// gpt-5-nano / gpt-5-mini models reject (they accept minimal, low, medium, high). So <c>minimal</c> is set
/// through the OpenAI raw options (<see cref="ChatCompletionOptions.ReasoningEffortLevel"/>), which every
/// supported provider type uses because all of them go through the OpenAI chat-completions client. The
/// other levels use the portable <see cref="ChatOptions.Reasoning"/>.
/// </para>
/// <para>
/// Their replacements (gpt-6-luna, gpt-6.1-terra, since 2026-12-11) accept none, low, medium, high, xhigh
/// and max but not minimal, so the default roles use <c>none</c>.
/// </para>
/// </summary>
internal static class AiReasoningEffort
{
    public const string Minimal = "minimal";

    private static readonly Dictionary<string, ReasoningEffort> Portable = new(StringComparer.OrdinalIgnoreCase)
    {
        ["none"] = ReasoningEffort.None,
        ["low"] = ReasoningEffort.Low,
        ["medium"] = ReasoningEffort.Medium,
        ["high"] = ReasoningEffort.High,
        ["xhigh"] = ReasoningEffort.ExtraHigh,
    };

    public static IEnumerable<string> ValidValues => Portable.Keys.Prepend(Minimal);

    public static bool IsValid(string? value) =>
        string.IsNullOrWhiteSpace(value)
        || string.Equals(value, Minimal, StringComparison.OrdinalIgnoreCase)
        || Portable.ContainsKey(value);

    /// <summary>
    /// Sets the effort on <paramref name="options"/> unless the caller already chose one through
    /// <see cref="ChatOptions.Reasoning"/>.
    /// </summary>
    public static void Apply(ChatOptions options, string? effort)
    {
        if (string.IsNullOrWhiteSpace(effort) || options.Reasoning?.Effort is not null)
        {
            return;
        }

        if (Portable.TryGetValue(effort, out var portable))
        {
            options.Reasoning = new ReasoningOptions { Effort = portable };
            return;
        }

        var level = new ChatReasoningEffortLevel(effort.ToLowerInvariant());
        var callerFactory = options.RawRepresentationFactory;
        options.RawRepresentationFactory = client =>
        {
            var raw = callerFactory?.Invoke(client);
            if (raw is null)
            {
                return CreateRaw(level);
            }

            if (raw is ChatCompletionOptions completion)
            {
                SetLevelIfUnset(completion, level);
            }

            return raw;
        };
    }

    private static ChatCompletionOptions CreateRaw(ChatReasoningEffortLevel level) => new() { ReasoningEffortLevel = level };

    private static void SetLevelIfUnset(ChatCompletionOptions options, ChatReasoningEffortLevel level) => options.ReasoningEffortLevel ??= level;

    /// <summary>The raw OpenAI reasoning level set by <see cref="Apply"/>, for tests and diagnostics.</summary>
    public static string? GetRawLevel(ChatOptions options) =>
        (options.RawRepresentationFactory?.Invoke(null!) as ChatCompletionOptions)?.ReasoningEffortLevel?.ToString();
}
