using Memorith.TestKit;
using Shouldly;

namespace Memorith.Core.Tests;

public class FakeClockTests
{
    [Fact]
    public void Advance_moves_the_current_time_forward()
    {
        var start = new DateTimeOffset(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);
        var clock = new FakeClock(start);

        clock.Advance(TimeSpan.FromMinutes(30));

        clock.GetUtcNow().ShouldBe(start.AddMinutes(30));
    }
}
