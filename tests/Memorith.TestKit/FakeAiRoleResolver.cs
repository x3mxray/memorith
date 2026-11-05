using Memorith.Core.Ai;
using Microsoft.Extensions.AI;

namespace Memorith.TestKit;

/// <summary>
/// An <see cref="IAiRoleResolver"/> for domain tests: every chat role gets its own
/// <see cref="FakeChatClient"/> (created on first use), and embeddings come from one
/// <see cref="FakeEmbeddingGenerator"/>. No middleware, budget or telemetry is applied.
/// </summary>
public sealed class FakeAiRoleResolver(FakeEmbeddingGenerator? embeddings = null) : IAiRoleResolver
{
    private readonly Dictionary<AiRole, FakeChatClient> _chat = [];
    private readonly Lock _lock = new();

    public FakeEmbeddingGenerator Embeddings { get; } = embeddings ?? new FakeEmbeddingGenerator();

    /// <summary>The fake behind <paramref name="role"/>; script its responses before the code under test runs.</summary>
    public FakeChatClient Chat(AiRole role)
    {
        lock (_lock)
        {
            if (!_chat.TryGetValue(role, out var client))
            {
                client = new FakeChatClient($"fake-{role.ToString().ToLowerInvariant()}");
                _chat[role] = client;
            }

            return client;
        }
    }

    public IChatClient GetChatClient(AiRole role) => Chat(role);

    public IEmbeddingGenerator<string, Embedding<float>> GetEmbeddingGenerator(AiRole role = AiRole.Embedding) => Embeddings;

    public AiRoleInfo Describe(AiRole role) =>
        role == AiRole.Embedding
            ? new AiRoleInfo(role, "fake", Embeddings.ModelId, Embeddings.Dimensions)
            : new AiRoleInfo(role, "fake", Chat(role).ModelId, null);
}
