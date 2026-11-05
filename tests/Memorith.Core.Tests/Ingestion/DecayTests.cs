using Memorith.Core.Behaviour;
using Shouldly;

namespace Memorith.Core.Tests.Ingestion;

public class DecayTests
{
    private static readonly DateTimeOffset T0 = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan HalfLife = TimeSpan.FromDays(10);

    [Fact]
    public void A_score_halves_every_half_life()
    {
        Decay.Factor(TimeSpan.Zero, HalfLife).ShouldBe(1.0);
        Decay.Factor(HalfLife, HalfLife).ShouldBe(0.5, 1e-12);
        Decay.Factor(HalfLife * 2, HalfLife).ShouldBe(0.25, 1e-12);
        Decay.Factor(HalfLife / 2, HalfLife).ShouldBe(Math.Sqrt(0.5), 1e-12);
        Decay.ScoreAt(8, T0, T0 + (HalfLife * 3), HalfLife).ShouldBe(1.0, 1e-12);
    }

    [Fact]
    public void A_score_never_grows_when_read_before_its_time()
    {
        Decay.Factor(TimeSpan.FromDays(-3), HalfLife).ShouldBe(1.0);
        Decay.ScoreAt(4, T0, T0 - TimeSpan.FromDays(3), HalfLife).ShouldBe(4);
    }

    [Fact]
    public void The_half_life_must_be_positive()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => Decay.Factor(TimeSpan.FromDays(1), TimeSpan.Zero));
        Should.Throw<ArgumentOutOfRangeException>(() => Decay.Factor(TimeSpan.FromDays(1), TimeSpan.FromDays(-1)));
    }

    [Fact]
    public void Accumulating_in_order_decays_the_old_score_then_adds_the_weight()
    {
        var result = Decay.Accumulate(4, T0, weight: 1, T0 + HalfLife, HalfLife);

        result.Score.ShouldBe(3.0, 1e-12);
        result.ScoredAt.ShouldBe(T0 + HalfLife);
    }

    [Fact]
    public void A_late_event_is_decayed_forward_and_keeps_the_score_time()
    {
        var result = Decay.Accumulate(4, T0 + HalfLife, weight: 2, T0, HalfLife);

        result.Score.ShouldBe(5.0, 1e-12);
        result.ScoredAt.ShouldBe(T0 + HalfLife);
    }

    [Fact]
    public void The_result_does_not_depend_on_arrival_order()
    {
        var events = new (double Weight, DateTimeOffset At)[]
        {
            (1, T0), (3, T0 + TimeSpan.FromDays(2)), (5, T0 + TimeSpan.FromDays(7)), (1, T0 + TimeSpan.FromDays(21)),
        };

        var inOrder = Fold(events);
        var reversed = Fold([.. events.Reverse()]);
        var shuffled = Fold([events[2], events[0], events[3], events[1]]);
        var readAt = T0 + TimeSpan.FromDays(30);

        var expected = events.Sum(e => e.Weight * Math.Pow(2, -((readAt - e.At) / HalfLife)));
        Decay.ScoreAt(inOrder.Score, inOrder.ScoredAt, readAt, HalfLife).ShouldBe(expected, 1e-9);
        Decay.ScoreAt(reversed.Score, reversed.ScoredAt, readAt, HalfLife).ShouldBe(expected, 1e-9);
        Decay.ScoreAt(shuffled.Score, shuffled.ScoredAt, readAt, HalfLife).ShouldBe(expected, 1e-9);
    }

    [Fact]
    public void Combining_two_scores_decays_both_to_the_later_time()
    {
        var combined = Decay.Combine(new DecayedScore(4, T0), new DecayedScore(1, T0 + HalfLife), HalfLife);

        combined.Score.ShouldBe(3.0, 1e-12);
        combined.ScoredAt.ShouldBe(T0 + HalfLife);
        Decay.Combine(new DecayedScore(1, T0 + HalfLife), new DecayedScore(4, T0), HalfLife).ShouldBe(combined);
    }

    [Theory]
    [InlineData(2.9, 3.1, 3.0, true)]
    [InlineData(2.9, 3.0, 3.0, true)]
    [InlineData(3.0, 3.5, 3.0, false)]
    [InlineData(1.0, 2.0, 3.0, false)]
    [InlineData(3.5, 2.0, 3.0, false)]
    public void A_threshold_is_crossed_only_on_the_way_up(double before, double after, double threshold, bool crossed) =>
        Decay.CrossedUp(before, after, threshold).ShouldBe(crossed);

    [Fact]
    public void An_aggregate_accumulates_merges_and_normalizes_its_key()
    {
        var tenant = Guid.CreateVersion7();
        var a = new BehaviourAggregate(tenant, Guid.CreateVersion7(), AffinityDimension.Brand, "  NIKE ", T0);
        a.Key.ShouldBe("nike");
        new BehaviourAggregate(tenant, Guid.CreateVersion7(), AffinityDimension.Product, " SKU-1 ", T0).Key.ShouldBe("SKU-1", "SKUs keep their case");
        a.Add(4, T0, HalfLife);
        a.ScoreAt(T0 + HalfLife, HalfLife).ShouldBe(2.0, 1e-12);

        var b = new BehaviourAggregate(tenant, Guid.CreateVersion7(), AffinityDimension.Brand, "nike", T0 + HalfLife);
        b.Add(1, T0 + HalfLife, HalfLife);
        a.MergeFrom(b, HalfLife);

        a.Score.ShouldBe(3.0, 1e-12);
        a.UpdatedAt.ShouldBe(T0 + HalfLife);

        var other = new BehaviourAggregate(tenant, Guid.CreateVersion7(), AffinityDimension.Category, "nike", T0);
        Should.Throw<ArgumentException>(() => a.MergeFrom(other, HalfLife));
        new BehaviourAggregate(tenant, Guid.CreateVersion7(), AffinityDimension.Brand, new string('x', 300), T0).Key.Length
            .ShouldBe(BehaviourAggregate.MaxKeyLength);
    }

    [Theory]
    [InlineData(0, "0-25")]
    [InlineData(24.99, "0-25")]
    [InlineData(25, "25-50")]
    [InlineData(99.5, "50-100")]
    [InlineData(100, "100+")]
    [InlineData(1234, "100+")]
    public void Prices_map_to_bands(decimal price, string band) =>
        PriceBands.For(price, [25m, 50m, 100m]).ShouldBe(band);

    [Fact]
    public void Price_bands_reject_bad_input()
    {
        PriceBands.For(12.5m, []).ShouldBe("0+");
        PriceBands.For(30m, [12.5m, 99.99m]).ShouldBe("12.5-99.99");
        Should.Throw<ArgumentOutOfRangeException>(() => PriceBands.For(-1m, [25m]));
        Should.Throw<ArgumentException>(() => PriceBands.For(60m, [50m, 25m]));
    }

    private static DecayedScore Fold(IEnumerable<(double Weight, DateTimeOffset At)> events)
    {
        var score = new DecayedScore(0, T0);
        foreach (var (weight, at) in events)
        {
            score = Decay.Accumulate(score.Score, score.ScoredAt, weight, at, HalfLife);
        }

        return score;
    }
}
