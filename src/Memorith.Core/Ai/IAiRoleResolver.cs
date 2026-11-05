using Microsoft.Extensions.AI;

namespace Memorith.Core.Ai;

/// <summary>
/// Hands out model clients by <see cref="AiRole"/>. The returned clients already carry the role's
/// defaults (model, reasoning effort, output-token cap, embedding dimensions), telemetry,
/// retry/timeout and the per-tenant budget guard. Clients are cached; callers must not dispose them.
/// </summary>
public interface IAiRoleResolver
{
    /// <summary>Gets the chat client configured for <paramref name="role"/>.</summary>
    /// <exception cref="AiConfigurationException">The role or its provider is not configured correctly.</exception>
    IChatClient GetChatClient(AiRole role);

    /// <summary>Gets the embedding generator configured for <paramref name="role"/>.</summary>
    /// <exception cref="AiConfigurationException">The role or its provider is not configured correctly.</exception>
    IEmbeddingGenerator<string, Embedding<float>> GetEmbeddingGenerator(AiRole role = AiRole.Embedding);

    /// <summary>
    /// Describes what a role resolves to (provider and model), e.g. to store the embedding model name
    /// next to a vector.
    /// </summary>
    /// <exception cref="AiConfigurationException">The role is not configured.</exception>
    AiRoleInfo Describe(AiRole role);
}

/// <summary>What a role resolves to.</summary>
/// <param name="Role">The role.</param>
/// <param name="Provider">The provider name from <c>Ai:Providers</c>.</param>
/// <param name="Model">The model id sent to the provider.</param>
/// <param name="Dimensions">Embedding dimensions, when configured.</param>
public sealed record AiRoleInfo(AiRole Role, string Provider, string Model, int? Dimensions);
