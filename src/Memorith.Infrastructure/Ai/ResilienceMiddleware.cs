using System.ClientModel;
using Memorith.Core.Ai;
using Microsoft.Extensions.AI;
using Polly;
using Polly.Retry;
using Polly.Timeout;

namespace Memorith.Infrastructure.Ai;

/// <summary>Builds the retry + per-attempt timeout pipeline used around every model call.</summary>
internal static class AiResilience
{
    public static ResiliencePipeline Create(AiResilienceOptions options, TimeProvider timeProvider)
    {
        var builder = new ResiliencePipelineBuilder { TimeProvider = timeProvider };

        if (options.MaxRetryAttempts > 0)
        {
            builder.AddRetry(new RetryStrategyOptions
            {
                MaxRetryAttempts = options.MaxRetryAttempts,
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                Delay = options.BaseDelay,
                ShouldHandle = args => ValueTask.FromResult(
                    args.Outcome.Exception is { } ex && IsTransient(ex, args.Context.CancellationToken)),
            });
        }

        if (options.AttemptTimeout > TimeSpan.Zero)
        {
            builder.AddTimeout(options.AttemptTimeout);
        }

        return builder.Build();
    }

    internal static bool IsTransient(Exception exception, CancellationToken callerToken) => exception switch
    {
        BudgetExceededException or AiConfigurationException => false,
        TimeoutRejectedException => true,
        ClientResultException { Status: 0 or 408 or 429 or >= 500 } => true,
        HttpRequestException => true,
        OperationCanceledException => !callerToken.IsCancellationRequested,
        _ => false,
    };
}

/// <summary>
/// Retry and timeout for chat calls. Streaming calls are passed through unchanged, because a stream
/// that has already produced output cannot be replayed safely.
/// </summary>
internal sealed class ResilientChatClient(IChatClient innerClient, ResiliencePipeline pipeline) : DelegatingChatClient(innerClient)
{
    public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        // Materialise once so every attempt sends the same messages.
        var list = messages as IList<ChatMessage> ?? [.. messages];
        return pipeline.ExecuteAsync(
            static async (state, ct) => await state.Self.CallInnerAsync(state.List, state.Options, ct).ConfigureAwait(false),
            (Self: this, List: list, Options: options),
            cancellationToken).AsTask();
    }

    private Task<ChatResponse> CallInnerAsync(IList<ChatMessage> messages, ChatOptions? options, CancellationToken cancellationToken) =>
        base.GetResponseAsync(messages, options, cancellationToken);
}

/// <summary>Retry and timeout for embedding calls.</summary>
internal sealed class ResilientEmbeddingGenerator(IEmbeddingGenerator<string, Embedding<float>> innerGenerator, ResiliencePipeline pipeline)
    : DelegatingEmbeddingGenerator<string, Embedding<float>>(innerGenerator)
{
    public override Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = values as IList<string> ?? [.. values];
        return pipeline.ExecuteAsync(
            static async (state, ct) => await state.Self.CallInnerAsync(state.List, state.Options, ct).ConfigureAwait(false),
            (Self: this, List: list, Options: options),
            cancellationToken).AsTask();
    }

    private Task<GeneratedEmbeddings<Embedding<float>>> CallInnerAsync(IList<string> values, EmbeddingGenerationOptions? options, CancellationToken cancellationToken) =>
        base.GenerateAsync(values, options, cancellationToken);
}
