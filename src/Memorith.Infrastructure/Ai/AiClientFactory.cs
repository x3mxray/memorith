using System.ClientModel;
using System.ClientModel.Primitives;
using Memorith.Core.Ai;
using Microsoft.Extensions.AI;
using OpenAI;

namespace Memorith.Infrastructure.Ai;

/// <summary>
/// Creates the raw provider clients (no middleware) for a configured provider and model.
/// Replace it in tests to plug in fakes; the resolver adds the middleware around whatever this returns.
/// </summary>
public interface IAiClientFactory
{
    IChatClient CreateChatClient(string providerName, AiProviderOptions provider, string model);

    IEmbeddingGenerator<string, Embedding<float>> CreateEmbeddingGenerator(string providerName, AiProviderOptions provider, string model, int? dimensions);
}

/// <summary>
/// OpenAI, Ollama and other OpenAI-compatible endpoints, all through the OpenAI .NET SDK and
/// <c>Microsoft.Extensions.AI.OpenAI</c> (chat completions API). Ollama is reached through its
/// OpenAI-compatible <c>/v1</c> endpoint, so no extra package is needed.
/// </summary>
public sealed class OpenAIClientFactory : IAiClientFactory
{
    private static readonly Uri DefaultOllamaEndpoint = new("http://localhost:11434");

    public IChatClient CreateChatClient(string providerName, AiProviderOptions provider, string model) =>
        CreateClient(providerName, provider).GetChatClient(model).AsIChatClient();

    public IEmbeddingGenerator<string, Embedding<float>> CreateEmbeddingGenerator(string providerName, AiProviderOptions provider, string model, int? dimensions) =>
        CreateClient(providerName, provider).GetEmbeddingClient(model).AsIEmbeddingGenerator(dimensions);

    private static OpenAIClient CreateClient(string providerName, AiProviderOptions provider)
    {
        ArgumentNullException.ThrowIfNull(provider);

        var clientOptions = new OpenAIClientOptions
        {
            // Retries and timeouts are applied by the Memorith pipeline, so the SDK must not retry as well.
            // The SDK's own network timeout (100 s) stays as an outer safety net.
            RetryPolicy = new ClientRetryPolicy(maxRetries: 0),
        };

        string apiKey;
        if (string.Equals(provider.Type, AiProviderTypes.OpenAI, StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(provider.ApiKey))
            {
                throw new AiConfigurationException(
                    $"Missing API key for AI provider '{providerName}'. Set 'Ai:Providers:{providerName}:ApiKey' with " +
                    $"`dotnet user-secrets set \"Ai:Providers:{providerName}:ApiKey\" <key>` or the environment variable " +
                    $"'Ai__Providers__{providerName}__ApiKey'. Never put it in appsettings*.json.");
            }

            apiKey = provider.ApiKey;
            if (provider.Endpoint is not null)
            {
                clientOptions.Endpoint = provider.Endpoint;
            }
        }
        else if (string.Equals(provider.Type, AiProviderTypes.Ollama, StringComparison.OrdinalIgnoreCase))
        {
            // Ollama ignores the key, but the SDK requires a non-empty one.
            apiKey = string.IsNullOrWhiteSpace(provider.ApiKey) ? "ollama" : provider.ApiKey;
            clientOptions.Endpoint = WithV1Path(provider.Endpoint ?? DefaultOllamaEndpoint);
        }
        else if (string.Equals(provider.Type, AiProviderTypes.OpenAICompatible, StringComparison.OrdinalIgnoreCase))
        {
            apiKey = string.IsNullOrWhiteSpace(provider.ApiKey) ? "unused" : provider.ApiKey;
            clientOptions.Endpoint = provider.Endpoint
                ?? throw new AiConfigurationException($"AI provider '{providerName}' of type OpenAICompatible needs 'Ai:Providers:{providerName}:Endpoint'.");
        }
        else
        {
            throw UnknownProviderType(providerName, provider.Type);
        }

        return new OpenAIClient(new ApiKeyCredential(apiKey), clientOptions);
    }

    internal static AiConfigurationException UnknownProviderType(string providerName, string? type) =>
        new($"AI provider '{providerName}' has unknown Type '{type}'. Supported: {string.Join(", ", AiProviderTypes.All)}.");

    private static Uri WithV1Path(Uri endpoint) =>
        endpoint.AbsolutePath is "" or "/" ? new Uri(endpoint, "/v1") : endpoint;
}
