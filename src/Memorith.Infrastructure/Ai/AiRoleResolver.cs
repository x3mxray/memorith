using Memorith.Core.Ai;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly;

namespace Memorith.Infrastructure.Ai;

/// <summary>
/// Builds and caches one client pipeline per role. Pipeline, outermost first:
/// role defaults → budget guard and usage metrics → OpenTelemetry (gen_ai spans and metrics) →
/// retry and timeout → provider client.
/// </summary>
internal sealed class AiRoleResolver(
    IOptions<AiOptions> options,
    IAiClientFactory clientFactory,
    AiUsageTracker usageTracker,
    TimeProvider timeProvider,
    IServiceProvider services,
    ILoggerFactory? loggerFactory = null) : IAiRoleResolver, IDisposable
{
    private readonly AiOptions _options = options.Value;
    private readonly ResiliencePipeline _resilience = AiResilience.Create(options.Value.Resilience, timeProvider);
    private readonly Dictionary<AiRole, IChatClient> _chatClients = [];
    private readonly Dictionary<AiRole, IEmbeddingGenerator<string, Embedding<float>>> _embeddingGenerators = [];
    private readonly Lock _lock = new();

    public IChatClient GetChatClient(AiRole role)
    {
        lock (_lock)
        {
            if (!_chatClients.TryGetValue(role, out var client))
            {
                client = BuildChatClient(role);
                _chatClients[role] = client;
            }

            return client;
        }
    }

    public IEmbeddingGenerator<string, Embedding<float>> GetEmbeddingGenerator(AiRole role = AiRole.Embedding)
    {
        lock (_lock)
        {
            if (!_embeddingGenerators.TryGetValue(role, out var generator))
            {
                generator = BuildEmbeddingGenerator(role);
                _embeddingGenerators[role] = generator;
            }

            return generator;
        }
    }

    public AiRoleInfo Describe(AiRole role)
    {
        var (_, roleOptions) = GetRole(role);
        return new AiRoleInfo(role, roleOptions.Provider, roleOptions.Model, roleOptions.Dimensions);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            foreach (var client in _chatClients.Values)
            {
                client.Dispose();
            }

            foreach (var generator in _embeddingGenerators.Values)
            {
                generator.Dispose();
            }

            _chatClients.Clear();
            _embeddingGenerators.Clear();
        }
    }

    internal static bool TryParseRole(string name, out AiRole role) =>
        Enum.TryParse(name, ignoreCase: true, out role) && Enum.IsDefined(role) && !char.IsDigit(name.TrimStart()[0]);

    private IChatClient BuildChatClient(AiRole role)
    {
        var (provider, roleOptions) = GetRole(role);
        var inner = clientFactory.CreateChatClient(roleOptions.Provider, provider, roleOptions.Model);

        return new ChatClientBuilder(inner)
            .Use(c => new RoleDefaultsChatClient(c, roleOptions))
            .Use(c => new UsageChatClient(c, usageTracker, role, roleOptions.Model))
            .UseOpenTelemetry(loggerFactory, AiTelemetry.SourceName)
            .Use(c => new ResilientChatClient(c, _resilience))
            .Build(services);
    }

    private IEmbeddingGenerator<string, Embedding<float>> BuildEmbeddingGenerator(AiRole role)
    {
        var (provider, roleOptions) = GetRole(role);
        var inner = clientFactory.CreateEmbeddingGenerator(roleOptions.Provider, provider, roleOptions.Model, roleOptions.Dimensions);

        return new EmbeddingGeneratorBuilder<string, Embedding<float>>(inner)
            .Use(g => new RoleDefaultsEmbeddingGenerator(g, roleOptions))
            .Use(g => new UsageEmbeddingGenerator(g, usageTracker, role, roleOptions.Model))
            .UseOpenTelemetry(loggerFactory, AiTelemetry.SourceName)
            .Use(g => new ResilientEmbeddingGenerator(g, _resilience))
            .Build(services);
    }

    private (AiProviderOptions Provider, AiRoleOptions Role) GetRole(AiRole role)
    {
        if (!Enum.IsDefined(role) || !_options.Roles.TryGetValue(role.ToString(), out var roleOptions))
        {
            throw new AiConfigurationException($"AI role '{role}' is not configured. Add it under 'Ai:Roles:{role}' with a Provider and a Model.");
        }

        if (!_options.Providers.TryGetValue(roleOptions.Provider, out var provider))
        {
            throw new AiConfigurationException($"AI role '{role}' uses provider '{roleOptions.Provider}', which is not defined in 'Ai:Providers'.");
        }

        if (!AiProviderTypes.All.Contains(provider.Type, StringComparer.OrdinalIgnoreCase))
        {
            throw OpenAIClientFactory.UnknownProviderType(roleOptions.Provider, provider.Type);
        }

        return (provider, roleOptions);
    }
}
