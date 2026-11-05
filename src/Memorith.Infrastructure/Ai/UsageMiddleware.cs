using System.Runtime.CompilerServices;
using Memorith.Core.Ai;
using Microsoft.Extensions.AI;

namespace Memorith.Infrastructure.Ai;

/// <summary>Budget guard before the call; token and cost metrics and the budget counter after it.</summary>
internal sealed class UsageChatClient(IChatClient innerClient, AiUsageTracker tracker, AiRole role, string model) : DelegatingChatClient(innerClient)
{
    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        await tracker.EnsureWithinBudgetAsync(cancellationToken).ConfigureAwait(false);
        var response = await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        await tracker.RecordAsync(role, model, response.Usage, cancellationToken).ConfigureAwait(false);
        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await tracker.EnsureWithinBudgetAsync(cancellationToken).ConfigureAwait(false);

        UsageDetails? usage = null;
        await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken).ConfigureAwait(false))
        {
            foreach (var content in update.Contents)
            {
                if (content is UsageContent usageContent)
                {
                    usage ??= new UsageDetails();
                    usage.Add(usageContent.Details);
                }
            }

            yield return update;
        }

        await tracker.RecordAsync(role, model, usage, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Budget guard and usage metrics for embeddings.</summary>
internal sealed class UsageEmbeddingGenerator(IEmbeddingGenerator<string, Embedding<float>> innerGenerator, AiUsageTracker tracker, AiRole role, string model)
    : DelegatingEmbeddingGenerator<string, Embedding<float>>(innerGenerator)
{
    public override async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        await tracker.EnsureWithinBudgetAsync(cancellationToken).ConfigureAwait(false);
        var embeddings = await base.GenerateAsync(values, options, cancellationToken).ConfigureAwait(false);
        await tracker.RecordAsync(role, model, embeddings.Usage, cancellationToken).ConfigureAwait(false);
        return embeddings;
    }
}
