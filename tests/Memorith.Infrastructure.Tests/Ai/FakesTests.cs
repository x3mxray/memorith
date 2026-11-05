using Memorith.TestKit;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Memorith.Infrastructure.Tests.Ai;

public class FakesTests
{
    [Fact]
    public async Task FakeChatClient_replays_its_script_and_records_requests()
    {
        var fake = new FakeChatClient().Respond("one", inputTokens: 7, outputTokens: 3).Respond("two");

        var first = await fake.GetResponseAsync("a", new ChatOptions { MaxOutputTokens = 9 }, TestContext.Current.CancellationToken);
        var second = await fake.GetStreamingResponseAsync("b", cancellationToken: TestContext.Current.CancellationToken)
            .ToChatResponseAsync(TestContext.Current.CancellationToken);

        first.Text.ShouldBe("one");
        first.Usage!.InputTokenCount.ShouldBe(7);
        second.Text.ShouldBe("two");
        fake.Requests.Count.ShouldBe(2);
        fake.Requests[0].Options!.MaxOutputTokens.ShouldBe(9);
        fake.LastRequest.Messages[0].Text.ShouldBe("b");
        await Should.ThrowAsync<InvalidOperationException>(() => fake.GetResponseAsync("c", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task FakeEmbeddingGenerator_is_deterministic_and_counts_calls()
    {
        var fake = new FakeEmbeddingGenerator(dimensions: 16);

        var a = await fake.GenerateAsync(["hello", "world"], cancellationToken: TestContext.Current.CancellationToken);
        var b = await fake.GenerateAsync(["hello"], new EmbeddingGenerationOptions { Dimensions = 8 }, TestContext.Current.CancellationToken);

        a[0].Vector.Length.ShouldBe(16);
        a[0].Vector.ToArray().ShouldBe(FakeEmbeddingGenerator.Vector("hello", 16));
        a[0].Vector.ToArray().ShouldNotBe(a[1].Vector.ToArray());
        b[0].Vector.Length.ShouldBe(8);
        MathF.Sqrt(a[0].Vector.ToArray().Sum(v => v * v)).ShouldBe(1f, tolerance: 1e-5f);
        fake.CallCount.ShouldBe(2);
        fake.ValueCount.ShouldBe(3);
    }
}
