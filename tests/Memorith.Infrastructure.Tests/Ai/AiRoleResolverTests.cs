using Memorith.Core.Ai;
using Memorith.Infrastructure.Ai;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Memorith.Infrastructure.Tests.Ai;

public class AiRoleResolverTests
{
    [Fact]
    public async Task Chat_role_resolves_to_the_configured_provider_and_model()
    {
        using var host = new AiTestHost();
        host.Factory.Chat("gpt-5-nano").Respond("ok");

        var client = host.Resolver.GetChatClient(AiRole.Extraction);
        var response = await client.GetResponseAsync("hi", cancellationToken: TestContext.Current.CancellationToken);

        response.Text.ShouldBe("ok");
        host.Factory.Created.ShouldBe([("openai", "gpt-5-nano", null)]);
        host.Resolver.Describe(AiRole.Extraction).ShouldBe(new AiRoleInfo(AiRole.Extraction, "openai", "gpt-5-nano", null));
    }

    [Fact]
    public void Clients_are_cached_per_role()
    {
        using var host = new AiTestHost();

        var first = host.Resolver.GetChatClient(AiRole.Extraction);
        var second = host.Resolver.GetChatClient(AiRole.Extraction);
        var other = host.Resolver.GetChatClient(AiRole.Consolidation);

        second.ShouldBeSameAs(first);
        other.ShouldNotBeSameAs(first);
        host.Factory.Created.Count.ShouldBe(2);
    }

    [Fact]
    public async Task Embedding_role_passes_and_enforces_its_dimensions()
    {
        using var host = new AiTestHost();

        var generator = host.Resolver.GetEmbeddingGenerator();
        var result = await generator.GenerateAsync(["red running shoes"], new EmbeddingGenerationOptions { Dimensions = 64 }, TestContext.Current.CancellationToken);

        host.Factory.Created.ShouldBe([("openai", "text-embedding-3-small", 512)]);
        host.Factory.Embeddings.LastOptions!.Dimensions.ShouldBe(512);
        host.Factory.Embeddings.LastOptions.ModelId.ShouldBe("text-embedding-3-small");
        result[0].Vector.Length.ShouldBe(512);
        host.Resolver.Describe(AiRole.Embedding).Dimensions.ShouldBe(512);
    }

    [Fact]
    public void Resolving_a_role_that_is_not_configured_fails_with_a_clear_message()
    {
        using var host = new AiTestHost();

        var ex = Should.Throw<AiConfigurationException>(() => host.Resolver.GetChatClient(AiRole.Rerank));

        ex.Message.ShouldContain("'Rerank' is not configured");
        Should.Throw<AiConfigurationException>(() => host.Resolver.GetChatClient((AiRole)42));
    }

    [Fact]
    public void Unknown_role_name_in_configuration_fails_validation()
    {
        using var host = new AiTestHost(new Dictionary<string, string?>
        {
            ["Ai:Roles:Summarise:Provider"] = "openai",
            ["Ai:Roles:Summarise:Model"] = "gpt-5-nano",
        });

        var ex = Should.Throw<OptionsValidationException>(() => host.Services.GetRequiredService<IOptions<AiOptions>>().Value);

        ex.Message.ShouldContain("unknown AI role 'Summarise'");
    }

    [Fact]
    public void Role_pointing_at_an_undefined_provider_fails_validation()
    {
        using var host = new AiTestHost(new Dictionary<string, string?> { ["Ai:Roles:Extraction:Provider"] = "azure" });

        var ex = Should.Throw<OptionsValidationException>(() => host.Services.GetRequiredService<IOptions<AiOptions>>().Value);

        ex.Message.ShouldContain("Provider 'azure' is not defined in Ai:Providers");
    }

    [Fact]
    public void Unknown_provider_type_fails_validation()
    {
        using var host = new AiTestHost(new Dictionary<string, string?> { ["Ai:Providers:local:Type"] = "Gemini" });

        var ex = Should.Throw<OptionsValidationException>(() => host.Services.GetRequiredService<IOptions<AiOptions>>().Value);

        ex.Message.ShouldContain("unknown Type 'Gemini'");
    }

    [Fact]
    public void Invalid_reasoning_effort_fails_validation()
    {
        using var host = new AiTestHost(new Dictionary<string, string?> { ["Ai:Roles:Extraction:ReasoningEffort"] = "tiny" });

        var ex = Should.Throw<OptionsValidationException>(() => host.Services.GetRequiredService<IOptions<AiOptions>>().Value);

        ex.Message.ShouldContain("ReasoningEffort 'tiny'");
    }

    [Fact]
    public void OpenAI_provider_without_api_key_fails_with_a_missing_api_key_message()
    {
        var factory = new OpenAIClientFactory();

        var ex = Should.Throw<AiConfigurationException>(() =>
            factory.CreateChatClient("openai", new AiProviderOptions { Type = "OpenAI" }, "gpt-5-nano"));

        ex.Message.ShouldContain("Missing API key");
        ex.Message.ShouldContain("dotnet user-secrets set \"Ai:Providers:openai:ApiKey\"");
    }

    [Fact]
    public void Ollama_and_OpenAI_compatible_providers_need_no_api_key()
    {
        var factory = new OpenAIClientFactory();

        using var ollama = factory.CreateChatClient("local", new AiProviderOptions { Type = "Ollama" }, "qwen3:8b");
        using var compatible = factory.CreateEmbeddingGenerator(
            "vllm", new AiProviderOptions { Type = "OpenAICompatible", Endpoint = new Uri("http://localhost:8000/v1") }, "bge-m3", null);

        ollama.GetService<ChatClientMetadata>()!.ProviderUri!.ToString().ShouldBe("http://localhost:11434/v1");
        compatible.ShouldNotBeNull();
    }

    [Fact]
    public async Task Transient_failures_are_retried()
    {
        using var host = new AiTestHost();
        host.Factory.Chat("gpt-5-nano").Throw(new HttpRequestException("boom")).Respond("ok");

        var response = await host.Resolver.GetChatClient(AiRole.Extraction)
            .GetResponseAsync("hi", cancellationToken: TestContext.Current.CancellationToken);

        response.Text.ShouldBe("ok");
        host.Factory.Chat("gpt-5-nano").Requests.Count.ShouldBe(2);
    }

    [Fact]
    public async Task Non_transient_failures_are_not_retried()
    {
        using var host = new AiTestHost();
        host.Factory.Chat("gpt-5-nano").Throw(new InvalidOperationException("bad request")).Respond("unused");

        await Should.ThrowAsync<InvalidOperationException>(() => host.Resolver.GetChatClient(AiRole.Extraction)
            .GetResponseAsync("hi", cancellationToken: TestContext.Current.CancellationToken));

        host.Factory.Chat("gpt-5-nano").Requests.Count.ShouldBe(1);
    }
}
