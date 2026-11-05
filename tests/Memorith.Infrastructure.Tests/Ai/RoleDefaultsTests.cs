using Memorith.Core.Ai;
using Memorith.Infrastructure.Ai;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Memorith.Infrastructure.Tests.Ai;

public class RoleDefaultsTests
{
    [Theory]
    [InlineData(null, 600)]
    [InlineData(5000, 600)]
    [InlineData(100, 100)]
    public async Task MaxOutputTokens_is_a_hard_cap_per_role(int? requested, int expected)
    {
        using var host = new AiTestHost();
        var fake = host.Factory.Chat("gpt-5-nano").Respond("ok");

        await host.Resolver.GetChatClient(AiRole.Extraction).GetResponseAsync(
            "hi", requested is null ? null : new ChatOptions { MaxOutputTokens = requested }, TestContext.Current.CancellationToken);

        fake.LastRequest.Options!.MaxOutputTokens.ShouldBe(expected);
        fake.LastRequest.Options.ModelId.ShouldBe("gpt-5-nano");
    }

    [Fact]
    public async Task Caller_options_are_not_mutated()
    {
        using var host = new AiTestHost();
        host.Factory.Chat("gpt-5-nano").Respond("ok");
        var options = new ChatOptions { MaxOutputTokens = 5000 };

        await host.Resolver.GetChatClient(AiRole.Extraction).GetResponseAsync("hi", options, TestContext.Current.CancellationToken);

        options.MaxOutputTokens.ShouldBe(5000);
        options.RawRepresentationFactory.ShouldBeNull();
    }

    [Fact]
    public async Task Minimal_reasoning_effort_is_sent_through_the_OpenAI_raw_options()
    {
        using var host = new AiTestHost();
        var fake = host.Factory.Chat("gpt-5-nano").Respond("ok");

        await host.Resolver.GetChatClient(AiRole.Extraction).GetResponseAsync("hi", cancellationToken: TestContext.Current.CancellationToken);

        var options = fake.LastRequest.Options!;
        options.Reasoning.ShouldBeNull();
        AiReasoningEffort.GetRawLevel(options).ShouldBe("minimal");
    }

    [Fact]
    public async Task Other_reasoning_efforts_use_the_portable_ChatOptions_setting()
    {
        using var host = new AiTestHost();
        var fake = host.Factory.Chat("qwen3:8b").Respond("ok");

        await host.Resolver.GetChatClient(AiRole.Consolidation).GetResponseAsync("hi", cancellationToken: TestContext.Current.CancellationToken);

        fake.LastRequest.Options!.Reasoning!.Effort.ShouldBe(ReasoningEffort.Low);
        fake.LastRequest.Options.MaxOutputTokens.ShouldBeNull();
    }

    [Fact]
    public async Task An_explicit_caller_reasoning_effort_wins()
    {
        using var host = new AiTestHost();
        var fake = host.Factory.Chat("gpt-5-nano").Respond("ok");

        await host.Resolver.GetChatClient(AiRole.Extraction).GetResponseAsync(
            "hi", new ChatOptions { Reasoning = new ReasoningOptions { Effort = ReasoningEffort.Medium } }, TestContext.Current.CancellationToken);

        fake.LastRequest.Options!.Reasoning!.Effort.ShouldBe(ReasoningEffort.Medium);
        AiReasoningEffort.GetRawLevel(fake.LastRequest.Options).ShouldBeNull();
    }
}
