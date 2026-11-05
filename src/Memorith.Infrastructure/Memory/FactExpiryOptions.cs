namespace Memorith.Infrastructure.Memory;

/// <summary>The <c>Memory:Expiry</c> configuration section (the fact expiry job).</summary>
public sealed class FactExpiryOptions
{
    public const string SectionName = "Memory:Expiry";

    /// <summary>Whether this process runs the expiry job. Safe to run in several processes at once.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How often due facts are expired.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Facts expired per transaction, so one batch never holds many row locks.</summary>
    public int BatchSize { get; set; } = 500;
}
