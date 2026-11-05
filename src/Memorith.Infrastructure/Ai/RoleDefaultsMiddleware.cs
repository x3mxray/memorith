using Microsoft.Extensions.AI;

namespace Memorith.Infrastructure.Ai;

/// <summary>
/// Enforces a role's defaults on every request: the configured model, the reasoning effort (unless the
/// caller set one) and <c>MaxOutputTokens</c> as a hard cap (a caller may ask for less, never for more).
/// </summary>
internal sealed class RoleDefaultsChatClient(IChatClient innerClient, AiRoleOptions role) : DelegatingChatClient(innerClient)
{
    public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        base.GetResponseAsync(messages, Apply(options), cancellationToken);

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        base.GetStreamingResponseAsync(messages, Apply(options), cancellationToken);

    internal ChatOptions Apply(ChatOptions? options)
    {
        // Never mutate the caller's instance: it may be reused across calls.
        var effective = options?.Clone() ?? new ChatOptions();

        // The model is fixed by the role; domain code never picks one.
        effective.ModelId = role.Model;

        if (role.MaxOutputTokens is { } cap && (effective.MaxOutputTokens is null || effective.MaxOutputTokens > cap))
        {
            effective.MaxOutputTokens = cap;
        }

        AiReasoningEffort.Apply(effective, role.ReasoningEffort);
        return effective;
    }
}

/// <summary>Enforces the embedding role's model and <c>Dimensions</c>.</summary>
internal sealed class RoleDefaultsEmbeddingGenerator(IEmbeddingGenerator<string, Embedding<float>> innerGenerator, AiRoleOptions role)
    : DelegatingEmbeddingGenerator<string, Embedding<float>>(innerGenerator)
{
    public override Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        var effective = options?.Clone() ?? new EmbeddingGenerationOptions();
        effective.ModelId = role.Model;

        // Stored vectors have a fixed size, so the role's dimensions always win.
        if (role.Dimensions is { } dimensions)
        {
            effective.Dimensions = dimensions;
        }

        return base.GenerateAsync(values, effective, cancellationToken);
    }
}
