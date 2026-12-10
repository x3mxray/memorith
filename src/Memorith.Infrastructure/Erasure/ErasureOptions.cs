namespace Memorith.Infrastructure.Erasure;

/// <summary>The <c>Erasure</c> configuration section (GDPR erasure, T5.1).</summary>
public sealed class ErasureOptions
{
    public const string SectionName = "Erasure";

    /// <summary>
    /// When a pending request is published again if nothing completed it (a lost message, a Workers outage). The handler
    /// is idempotent, so a duplicate does no harm.
    /// </summary>
    public TimeSpan RedeliverAfter { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How often the erasure timer looks for due requests (Workers only).</summary>
    public TimeSpan TimerInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Requests the timer publishes per transaction.</summary>
    public int TimerBatchSize { get; set; } = 100;

    public ErasureCdpOptions Cdp { get; set; } = new();

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (RedeliverAfter <= TimeSpan.Zero)
        {
            errors.Add($"{SectionName}:RedeliverAfter must be positive.");
        }

        if (TimerInterval <= TimeSpan.Zero || TimerBatchSize < 1)
        {
            errors.Add($"{SectionName}:TimerInterval and {SectionName}:TimerBatchSize must be positive.");
        }

        if (Cdp.MaxAttempts < 1 || Cdp.RetryDelay <= TimeSpan.Zero || Cdp.MaxRetryDelay < Cdp.RetryDelay)
        {
            errors.Add($"{SectionName}:Cdp: MaxAttempts must be at least 1, RetryDelay positive and MaxRetryDelay at least RetryDelay.");
        }

        return errors;
    }
}

/// <summary>
/// <c>Erasure:Cdp</c>: CDP is cleared before Memorith's rows are deleted (the browser ids and synced keys are needed to
/// address it). A failed attempt keeps the guest erasing and is retried with backoff; after <see cref="MaxAttempts"/> the
/// data is erased anyway and the request records CDP as failed, for an operator.
/// </summary>
public sealed class ErasureCdpOptions
{
    public int MaxAttempts { get; set; } = 5;

    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromMinutes(1);

    public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromMinutes(15);
}
