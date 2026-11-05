using System.Globalization;
using Memorith.Core.Tenancy;

namespace Memorith.Core.Behaviour;

/// <summary>What a behaviour score is about.</summary>
public enum AffinityDimension
{
    Brand,
    Category,
    Product,

    /// <summary>A price band such as <c>25-50</c> (see <see cref="PriceBands"/>).</summary>
    PriceBand,
}

/// <summary>
/// A guest's decayed affinity for one key of one dimension (e.g. brand "Nike"), maintained in code from
/// behaviour signals (views, add-to-cart, orders, searches). Never produced by, or sent to, an LLM.
/// </summary>
public sealed class BehaviourAggregate : ITenantOwned
{
    /// <summary>Longest key stored; longer keys (free-form brands or categories) are cut.</summary>
    public const int MaxKeyLength = 200;

    public BehaviourAggregate(Guid tenantId, Guid guestId, AffinityDimension dimension, string key, DateTimeOffset updatedAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        TenantId = tenantId;
        GuestId = guestId;
        Dimension = dimension;
        Key = NormalizeKey(dimension, key);
        Score = 0;
        UpdatedAt = updatedAt;
    }

    public Guid TenantId { get; private set; }

    public Guid GuestId { get; private set; }

    public AffinityDimension Dimension { get; private set; }

    /// <summary>The normalized key: trimmed, lower-case (invariant), at most <see cref="MaxKeyLength"/> characters.</summary>
    public string Key { get; private set; }

    /// <summary>The score as of <see cref="UpdatedAt"/>; decay it with <see cref="Decay.ScoreAt"/> to read it later.</summary>
    public double Score { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>The decayed score at <paramref name="at"/>.</summary>
    public double ScoreAt(DateTimeOffset at, TimeSpan halfLife) => Decay.ScoreAt(Score, UpdatedAt, at, halfLife);

    /// <summary>Adds an event of <paramref name="weight"/> at <paramref name="at"/> (see <see cref="Decay.Accumulate"/>).</summary>
    public void Add(double weight, DateTimeOffset at, TimeSpan halfLife) =>
        Set(Decay.Accumulate(Score, UpdatedAt, weight, at, halfLife));

    /// <summary>Folds another guest's score for the same dimension and key into this one (identity merge).</summary>
    public void MergeFrom(BehaviourAggregate other, TimeSpan halfLife)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (other.Dimension != Dimension || !string.Equals(other.Key, Key, StringComparison.Ordinal))
        {
            throw new ArgumentException("Only aggregates of the same dimension and key can be merged.", nameof(other));
        }

        Set(Decay.Combine(new DecayedScore(Score, UpdatedAt), new DecayedScore(other.Score, other.UpdatedAt), halfLife));
    }

    /// <summary>
    /// Trims and cuts the key. Brand, category and price band keys are also lower-cased (invariant), so
    /// "Nike" and "nike" are one key; product keys are SKUs and keep their case.
    /// </summary>
    public static string NormalizeKey(AffinityDimension dimension, string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var normalized = dimension == AffinityDimension.Product ? key.Trim() : key.Trim().ToLower(CultureInfo.InvariantCulture);
        return normalized.Length <= MaxKeyLength ? normalized : normalized[..MaxKeyLength];
    }

    private void Set(DecayedScore value)
    {
        Score = value.Score;
        UpdatedAt = value.ScoredAt;
    }
}
