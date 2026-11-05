namespace Memorith.TestKit;

/// <summary>
/// A <see cref="TimeProvider"/> whose current time is set by the test.
/// Fakes for <c>IChatClient</c> and <c>IEmbeddingGenerator</c> are added with the AI abstraction (T0.7).
/// </summary>
public sealed class FakeClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public FakeClock()
        : this(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero))
    {
    }

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now = _now.Add(by);

    public void Set(DateTimeOffset now) => _now = now;
}
