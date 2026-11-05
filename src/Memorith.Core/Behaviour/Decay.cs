namespace Memorith.Core.Behaviour;

/// <summary>
/// Exponential time decay for behaviour scores. A score is stored together with the time it was last
/// brought up to date; its value at any later time is <c>score · 2^(−Δt / halfLife)</c>, so after one
/// half-life an event counts half as much. Pure functions, no clock: every time is passed in.
/// </summary>
public static class Decay
{
    /// <summary>The factor a score is multiplied by after <paramref name="elapsed"/> (1 for zero or negative elapsed time).</summary>
    public static double Factor(TimeSpan elapsed, TimeSpan halfLife)
    {
        if (halfLife <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(halfLife), halfLife, "The half-life must be positive.");
        }

        return elapsed <= TimeSpan.Zero ? 1.0 : Math.Pow(2.0, -(elapsed / halfLife));
    }

    /// <summary>The value at <paramref name="at"/> of a score that was <paramref name="score"/> at <paramref name="scoredAt"/>.</summary>
    /// <remarks>Never grows backwards: asking for a time before <paramref name="scoredAt"/> returns <paramref name="score"/>.</remarks>
    public static double ScoreAt(double score, DateTimeOffset scoredAt, DateTimeOffset at, TimeSpan halfLife) =>
        score * Factor(at - scoredAt, halfLife);

    /// <summary>
    /// Adds an event of <paramref name="weight"/> that happened at <paramref name="at"/> to a score last brought
    /// up to date at <paramref name="scoredAt"/>. For an event in order (<paramref name="at"/> ≥ <paramref name="scoredAt"/>)
    /// the old score is decayed to <paramref name="at"/> and the weight added. For a late event the weight is
    /// decayed forward to <paramref name="scoredAt"/> instead, so the result does not depend on arrival order.
    /// </summary>
    public static DecayedScore Accumulate(double score, DateTimeOffset scoredAt, double weight, DateTimeOffset at, TimeSpan halfLife) =>
        at >= scoredAt
            ? new DecayedScore(ScoreAt(score, scoredAt, at, halfLife) + weight, at)
            : new DecayedScore(score + ScoreAt(weight, at, scoredAt, halfLife), scoredAt);

    /// <summary>
    /// Sums two scores of the same dimension and key (identity merge): both are decayed to the later of the
    /// two times and added.
    /// </summary>
    public static DecayedScore Combine(DecayedScore a, DecayedScore b, TimeSpan halfLife)
    {
        var at = a.ScoredAt >= b.ScoredAt ? a.ScoredAt : b.ScoredAt;
        return new DecayedScore(
            ScoreAt(a.Score, a.ScoredAt, at, halfLife) + ScoreAt(b.Score, b.ScoredAt, at, halfLife),
            at);
    }

    /// <summary>
    /// True when the decayed score went from below <paramref name="threshold"/> to at or above it.
    /// <paramref name="before"/> is the old score decayed to the same time as <paramref name="after"/>.
    /// </summary>
    public static bool CrossedUp(double before, double after, double threshold) =>
        before < threshold && after >= threshold;
}

/// <summary>A score and the time it is valid at.</summary>
public readonly record struct DecayedScore(double Score, DateTimeOffset ScoredAt);
