using Memorith.Core.Ingestion;
using Shouldly;

namespace Memorith.Core.Tests.Ingestion;

public class SessionRulesTests
{
    private static readonly DateTimeOffset T0 = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Gap = TimeSpan.FromMinutes(30);

    [Fact]
    public void The_first_signal_of_a_guest_starts_a_session() =>
        SessionRules.StartsNewSession(null, null, T0, null, Gap).ShouldBeTrue();

    [Theory]
    [InlineData(0, false)]
    [InlineData(29, false)]
    [InlineData(30, false)]
    [InlineData(31, true)]
    [InlineData(600, true)]
    public void A_gap_longer_than_the_inactivity_gap_starts_a_new_session(int minutesLater, bool expected) =>
        SessionRules.StartsNewSession(T0, null, T0.AddMinutes(minutesLater), null, Gap).ShouldBe(expected);

    [Fact]
    public void Exactly_the_gap_is_still_the_same_session_and_a_tick_more_is_not() =>
        SessionRules.StartsNewSession(T0, null, T0 + Gap + TimeSpan.FromTicks(1), null, Gap).ShouldBeTrue();

    [Fact]
    public void A_late_signal_never_starts_a_session() =>
        SessionRules.StartsNewSession(T0, "s1", T0.AddHours(-5), "s0", Gap).ShouldBeFalse();

    [Fact]
    public void A_new_caller_session_id_starts_a_new_session_even_within_the_gap()
    {
        SessionRules.StartsNewSession(T0, "s1", T0.AddMinutes(1), "s2", Gap).ShouldBeTrue();
        SessionRules.StartsNewSession(T0, "s1", T0.AddMinutes(1), "s1", Gap).ShouldBeFalse();

        // Only a change counts: a caller that starts or stops sending ids does not split the session.
        SessionRules.StartsNewSession(T0, null, T0.AddMinutes(1), "s1", Gap).ShouldBeFalse();
        SessionRules.StartsNewSession(T0, "s1", T0.AddMinutes(1), null, Gap).ShouldBeFalse();
    }

    [Fact]
    public void A_session_has_ended_once_the_gap_has_passed()
    {
        SessionRules.HasEnded(T0, T0 + Gap, Gap).ShouldBeFalse();
        SessionRules.HasEnded(T0, T0 + Gap + TimeSpan.FromSeconds(1), Gap).ShouldBeTrue();
    }

    [Fact]
    public void The_gap_must_be_positive() =>
        Should.Throw<ArgumentOutOfRangeException>(() => SessionRules.StartsNewSession(T0, null, T0, null, TimeSpan.Zero));

    [Fact]
    public void Guest_activity_counts_sessions_and_spots_a_return()
    {
        var state = new GuestActivity(Guid.CreateVersion7(), Guid.CreateVersion7());

        state.StartSession("a", null, T0).ShouldBeFalse("the first session is not a return");
        state.Touch(T0.AddMinutes(10));
        state.Touch(T0.AddMinutes(5));
        state.LastActivityAt.ShouldBe(T0.AddMinutes(10), "a late signal does not move the last activity back");

        state.StartSession("b", "ext-b", T0.AddHours(2)).ShouldBeTrue();
        state.SessionCount.ShouldBe(2);
        state.SessionId.ShouldBe("b");
        state.ExternalSessionId.ShouldBe("ext-b");
        state.SessionStartedAt.ShouldBe(T0.AddHours(2));
    }

    [Fact]
    public void Merging_activity_keeps_the_later_session_and_any_purchase()
    {
        var target = new GuestActivity(Guid.CreateVersion7(), Guid.CreateVersion7());
        target.StartSession("old", null, T0);
        var source = new GuestActivity(target.TenantId, Guid.CreateVersion7());
        source.StartSession("new", "ext", T0.AddHours(1));
        source.MarkOrdered();

        target.MergeFrom(source);

        target.SessionId.ShouldBe("new");
        target.LastActivityAt.ShouldBe(T0.AddHours(1));
        target.HasOrdered.ShouldBeTrue();
        target.SessionCount.ShouldBe(2);
    }
}

public class ExtractionBatchTests
{
    private static readonly DateTimeOffset T0 = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly BatchWindow Window = new(MaxSignals: 3, MaxAge: TimeSpan.FromMinutes(15), InactivityGap: TimeSpan.FromMinutes(10));

    private static ExtractionBatch NewBatch() => new(Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), T0);

    [Fact]
    public void Due_time_is_the_earlier_of_session_end_and_max_age()
    {
        var batch = NewBatch();
        batch.Add(Guid.CreateVersion7(), T0, Window);
        batch.DueAt.ShouldBe(T0.AddMinutes(10).AddMilliseconds(1), "session end comes first");

        batch.Touch(T0.AddMinutes(8), Window);
        batch.DueAt.ShouldBe(T0.AddMinutes(15), "activity pushed session end past max age");
    }

    [Fact]
    public void The_batch_closes_on_each_trigger()
    {
        var full = NewBatch();
        full.Add(Guid.CreateVersion7(), T0, Window);
        full.Add(Guid.CreateVersion7(), T0, Window);
        full.CloseReasonAt(T0, Window).ShouldBeNull();
        full.Add(Guid.CreateVersion7(), T0, Window);
        full.CloseReasonAt(T0, Window).ShouldBe(BatchCloseReason.MaxSignals);

        var idle = NewBatch();
        idle.Add(Guid.CreateVersion7(), T0, Window);
        idle.CloseReasonAt(T0.AddMinutes(10), Window).ShouldBeNull();
        idle.CloseReasonAt(T0.AddMinutes(11), Window).ShouldBe(BatchCloseReason.SessionEnd);

        var busy = NewBatch();
        busy.Add(Guid.CreateVersion7(), T0, Window);
        busy.Touch(T0.AddMinutes(9), Window);
        busy.CloseReasonAt(T0.AddMinutes(14), Window).ShouldBeNull();
        busy.CloseReasonAt(T0.AddMinutes(15), Window).ShouldBe(BatchCloseReason.MaxAge);
    }

    [Fact]
    public void A_signal_is_added_once()
    {
        var batch = NewBatch();
        var id = Guid.CreateVersion7();
        batch.Add(id, T0, Window).ShouldBeTrue();
        batch.Add(id, T0, Window).ShouldBeFalse();
        batch.SignalIds.ShouldBe([id]);
    }

    [Fact]
    public void Parked_batches_are_released_and_closed_batches_take_no_more_signals()
    {
        var batch = NewBatch();
        batch.Add(Guid.CreateVersion7(), T0, Window);
        batch.Close(BatchCloseReason.SessionEnd, T0.AddMinutes(11), park: true);
        batch.Status.ShouldBe(ExtractionBatchStatus.Parked);
        batch.CloseReasonAt(T0.AddHours(1), Window).ShouldBeNull();
        Should.Throw<InvalidOperationException>(() => batch.Add(Guid.CreateVersion7(), T0, Window));

        batch.Release(T0.AddDays(2));
        batch.Status.ShouldBe(ExtractionBatchStatus.Ready);
        batch.ReleasedAt.ShouldBe(T0.AddDays(2));
        Should.Throw<InvalidOperationException>(() => batch.Release(T0.AddDays(3)));

        var eager = NewBatch();
        eager.Close(BatchCloseReason.MaxAge, T0, park: false);
        eager.Status.ShouldBe(ExtractionBatchStatus.Ready);
        eager.CloseReason.ShouldBe(BatchCloseReason.MaxAge);
        Should.Throw<InvalidOperationException>(() => eager.Release(T0));
    }
}
