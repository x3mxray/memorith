using System.Diagnostics;
using Memorith.Core.Ai;
using Microsoft.Extensions.AI;

namespace Memorith.Evaluation.Extraction;

/// <summary>One model call made while evaluating a case: role, model, token counts as reported, wall time.</summary>
/// <param name="Role">The role called.</param>
/// <param name="Model">The model the role resolved to.</param>
/// <param name="InputTokens">Input tokens, cached ones included.</param>
/// <param name="CachedInputTokens">Input tokens served from the provider's prompt cache.</param>
/// <param name="OutputTokens">Output tokens, reasoning ones included.</param>
/// <param name="ReasoningTokens">Hidden reasoning tokens (billed as output).</param>
/// <param name="LatencyMs">Wall time of the call, retries included.</param>
/// <param name="Setup">
/// True for calls that only prepare the case (embedding the existing facts, which production embedded when it stored
/// them); they are left out of the cost per batch.
/// </param>
internal sealed record CallRecord(
    AiRole Role, string Model, long InputTokens, long CachedInputTokens, long OutputTokens, long ReasoningTokens, double LatencyMs, bool Setup);

/// <summary>Collects the calls of one case (flows with the async context).</summary>
internal sealed class CallLog
{
    private static readonly AsyncLocal<CallLog?> CurrentLog = new();
    private readonly List<CallRecord> _calls = [];
    private readonly Lock _lock = new();

    public static CallLog? Current => CurrentLog.Value;

    public bool Setup { get; set; }

    public IReadOnlyList<CallRecord> Calls
    {
        get
        {
            lock (_lock)
            {
                return [.. _calls];
            }
        }
    }

    /// <summary>Makes this log current for the calling async flow.</summary>
    public CallLog Activate()
    {
        CurrentLog.Value = this;
        return this;
    }

    public void Add(CallRecord call)
    {
        lock (_lock)
        {
            _calls.Add(call);
        }
    }
}

/// <summary>
/// Wraps the production <see cref="IAiRoleResolver"/> (with its role defaults, telemetry, retries and budget guard)
/// and records every call's tokens and latency in <see cref="CallLog.Current"/>.
/// </summary>
internal sealed class MeteredRoleResolver(IAiRoleResolver inner) : IAiRoleResolver
{
    public IChatClient GetChatClient(AiRole role) => new MeteredChatClient(inner.GetChatClient(role), role, inner.Describe(role).Model);

    public IEmbeddingGenerator<string, Embedding<float>> GetEmbeddingGenerator(AiRole role = AiRole.Embedding) =>
        new MeteredEmbeddingGenerator(inner.GetEmbeddingGenerator(role), role, inner.Describe(role).Model);

    public AiRoleInfo Describe(AiRole role) => inner.Describe(role);

    private static void Record(AiRole role, string model, UsageDetails? usage, Stopwatch stopwatch)
    {
        var log = CallLog.Current;
        log?.Add(new CallRecord(
            role,
            model,
            usage?.InputTokenCount ?? 0,
            usage?.CachedInputTokenCount ?? 0,
            usage?.OutputTokenCount ?? 0,
            usage?.ReasoningTokenCount ?? 0,
            stopwatch.Elapsed.TotalMilliseconds,
            log.Setup));
    }

    private sealed class MeteredChatClient(IChatClient inner, AiRole role, string model) : DelegatingChatClient(inner)
    {
        public override async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var stopwatch = Stopwatch.StartNew();
            var response = await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();
            Record(role, model, response.Usage, stopwatch);
            return response;
        }
    }

    private sealed class MeteredEmbeddingGenerator(IEmbeddingGenerator<string, Embedding<float>> inner, AiRole role, string model)
        : DelegatingEmbeddingGenerator<string, Embedding<float>>(inner)
    {
        public override async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            var stopwatch = Stopwatch.StartNew();
            var result = await base.GenerateAsync(values, options, cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();
            Record(role, model, result.Usage, stopwatch);
            return result;
        }
    }
}
