using Memorith.Core.Ai;
using Memorith.Infrastructure.Ai;
using Memorith.TestKit;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Memorith.Infrastructure.Tests.Ai;

/// <summary>Builds the real AI registration over in-memory configuration, with fake provider clients.</summary>
internal sealed class AiTestHost : IDisposable
{
    public static readonly Dictionary<string, string?> DefaultConfig = new()
    {
        ["Ai:Providers:openai:Type"] = "OpenAI",
        ["Ai:Providers:local:Type"] = "Ollama",
        ["Ai:Providers:local:Endpoint"] = "http://localhost:11434",
        ["Ai:Roles:Extraction:Provider"] = "openai",
        ["Ai:Roles:Extraction:Model"] = "gpt-5-nano",
        ["Ai:Roles:Extraction:ReasoningEffort"] = "minimal",
        ["Ai:Roles:Extraction:MaxOutputTokens"] = "600",
        ["Ai:Roles:Consolidation:Provider"] = "local",
        ["Ai:Roles:Consolidation:Model"] = "qwen3:8b",
        ["Ai:Roles:Consolidation:ReasoningEffort"] = "low",
        ["Ai:Roles:Embedding:Provider"] = "openai",
        ["Ai:Roles:Embedding:Model"] = "text-embedding-3-small",
        ["Ai:Roles:Embedding:Dimensions"] = "512",
        ["Ai:Budget:DailyTokenLimitPerTenant"] = "1000",
        ["Ai:Resilience:BaseDelay"] = "00:00:00",
    };

    private readonly ServiceProvider _services;

    public AiTestHost(IDictionary<string, string?>? overrides = null, IEnumerable<string>? remove = null, FakeClock? clock = null)
    {
        var values = new Dictionary<string, string?>(DefaultConfig);
        foreach (var key in remove ?? [])
        {
            values.Remove(key);
        }

        foreach (var (key, value) in overrides ?? new Dictionary<string, string?>())
        {
            values[key] = value;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        Clock = clock ?? new FakeClock(new DateTimeOffset(2026, 11, 5, 23, 0, 0, TimeSpan.Zero));

        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(Clock);
        services.AddSingleton<IAiClientFactory>(Factory);
        services.AddMemorithAi(configuration);
        _services = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    public FakeClock Clock { get; }

    public FakeAiClientFactory Factory { get; } = new();

    public IServiceProvider Services => _services;

    public IAiRoleResolver Resolver => _services.GetRequiredService<IAiRoleResolver>();

    public void Dispose() => _services.Dispose();
}

/// <summary>Hands out one <see cref="FakeChatClient"/> per model and records what was asked for.</summary>
internal sealed class FakeAiClientFactory : IAiClientFactory
{
    private readonly Dictionary<string, FakeChatClient> _chat = [];

    public List<(string Provider, string Model, int? Dimensions)> Created { get; } = [];

    public FakeEmbeddingGenerator Embeddings { get; } = new(dimensions: 1536);

    public FakeChatClient Chat(string model)
    {
        if (!_chat.TryGetValue(model, out var client))
        {
            client = new FakeChatClient(model);
            _chat[model] = client;
        }

        return client;
    }

    public IChatClient CreateChatClient(string providerName, AiProviderOptions provider, string model)
    {
        Created.Add((providerName, model, null));
        return Chat(model);
    }

    public IEmbeddingGenerator<string, Embedding<float>> CreateEmbeddingGenerator(string providerName, AiProviderOptions provider, string model, int? dimensions)
    {
        Created.Add((providerName, model, dimensions));
        return Embeddings;
    }
}
