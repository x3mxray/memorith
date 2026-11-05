using Memorith.Core.Ai;
using Memorith.Infrastructure.Ai;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Memorith.Infrastructure.Tests.Ai;

public class BudgetGuardTests
{
    // Limit is 1000 tokens per tenant per UTC day (AiTestHost); each scripted call uses 600.
    private static Task CallAsync(AiTestHost host) =>
        host.Resolver.GetChatClient(AiRole.Extraction).GetResponseAsync("hi", cancellationToken: TestContext.Current.CancellationToken);

    [Fact]
    public async Task Blocks_calls_once_the_daily_limit_is_reached_and_resets_the_next_UTC_day()
    {
        using var host = new AiTestHost();
        var fake = host.Factory.Chat("gpt-5-nano");
        for (var i = 0; i < 4; i++)
        {
            fake.Respond("ok", inputTokens: 500, outputTokens: 100);
        }

        using (AiCallContext.Begin("tenant-a"))
        {
            await CallAsync(host); // 0 used before â†’ 600
            await CallAsync(host); // 600 < 1000 â†’ 1200

            var ex = await Should.ThrowAsync<BudgetExceededException>(() => CallAsync(host));
            ex.TenantId.ShouldBe("tenant-a");
            ex.UsedTokens.ShouldBe(1200);
            ex.DailyLimit.ShouldBe(1000);
            ex.Day.ShouldBe(new DateOnly(2026, 11, 5));
            fake.Requests.Count.ShouldBe(2); // the provider was never called

            host.Clock.Advance(TimeSpan.FromHours(1)); // 2026-11-06 00:00 UTC
            await CallAsync(host);
        }

        fake.Requests.Count.ShouldBe(3);
    }

    [Fact]
    public async Task Budgets_are_per_tenant()
    {
        using var host = new AiTestHost();
        var fake = host.Factory.Chat("gpt-5-nano").Respond("ok", inputTokens: 1000, outputTokens: 0).Respond("ok");

        using (AiCallContext.Begin("tenant-a"))
        {
            await CallAsync(host);
            await Should.ThrowAsync<BudgetExceededException>(() => CallAsync(host));
        }

        using (AiCallContext.Begin("tenant-b"))
        {
            await CallAsync(host);
        }

        fake.Requests.Count.ShouldBe(2);
    }

    [Fact]
    public async Task Embedding_calls_count_against_the_same_budget()
    {
        using var host = new AiTestHost();
        var budget = (IAiBudgetStore)host.Services.GetService(typeof(IAiBudgetStore))!;

        using (AiCallContext.Begin("tenant-a"))
        {
            await host.Resolver.GetEmbeddingGenerator().GenerateAsync(["12345678"], cancellationToken: TestContext.Current.CancellationToken);
        }

        (await budget.GetUsedTokensAsync("tenant-a", new DateOnly(2026, 11, 5), TestContext.Current.CancellationToken)).ShouldBe(3);
    }

    [Fact]
    public async Task A_zero_limit_means_unlimited()
    {
        using var host = new AiTestHost(new Dictionary<string, string?> { ["Ai:Budget:DailyTokenLimitPerTenant"] = "0" });
        host.Factory.Chat("gpt-5-nano").Respond("ok", inputTokens: 5000).Respond("ok");

        using (AiCallContext.Begin("tenant-a"))
        {
            await CallAsync(host);
            await CallAsync(host);
        }
    }

    [Fact]
    public async Task In_memory_store_drops_previous_days()
    {
        var store = new InMemoryAiBudgetStore();
        var today = new DateOnly(2026, 11, 5);

        (await store.AddTokensAsync("t", today, 10, TestContext.Current.CancellationToken)).ShouldBe(10);
        (await store.AddTokensAsync("t", today, 5, TestContext.Current.CancellationToken)).ShouldBe(15);
        await store.AddTokensAsync("t", today.AddDays(1), 1, TestContext.Current.CancellationToken);

        (await store.GetUsedTokensAsync("t", today, TestContext.Current.CancellationToken)).ShouldBe(0);
        (await store.GetUsedTokensAsync("t", today.AddDays(1), TestContext.Current.CancellationToken)).ShouldBe(1);
    }

    [Fact]
    public void Call_context_scopes_nest_and_restore()
    {
        AiCallContext.Current.ShouldBeNull();
        using (AiCallContext.Begin("outer"))
        {
            using (AiCallContext.Begin("inner", AiRole.Playground))
            {
                AiCallContext.Current!.TenantId.ShouldBe("inner");
                AiCallContext.Current.RoleTag.ShouldBe(AiRole.Playground);
            }

            AiCallContext.Current!.TenantId.ShouldBe("outer");
        }

        AiCallContext.Current.ShouldBeNull();
    }
}
