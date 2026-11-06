namespace Memorith.IntegrationTests;

/// <summary>
/// Timing-sensitive tests (real-clock expiry waits, latency bounds, the whole-stack AppHost start) run in this
/// collection. xUnit runs it on its own, after the parallel collections, so the rest of the suite's Docker and
/// CPU load can't push them past their time limits. Each passes reliably alone; under full parallel load they
/// were flaky.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public static class SerialCollection
{
    public const string Name = "Serial (timing-sensitive)";
}
