using Memorith.Core.Guests;
using Memorith.Core.Signals;
using Memorith.Core.Tenancy;
using Shouldly;

namespace Memorith.Core.Tests;

public class DomainModelTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void An_erasure_request_records_cdp_failures_and_completes_once()
    {
        var request = new ErasureRequest(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "api/" + new string('x', 200), Now, Now.AddMinutes(5));
        request.RequestedBy.Length.ShouldBe(ErasureRequest.MaxRequestedByLength);
        (request.Status, request.Cdp, request.RetryAt).ShouldBe((ErasureStatus.Pending, ErasureCdpOutcome.Pending, Now.AddMinutes(5)));

        request.CdpFailed("event: HttpRequestException", Now.AddMinutes(1));
        (request.Attempts, request.LastError, request.RetryAt).ShouldBe((1, "event: HttpRequestException", Now.AddMinutes(1)));

        Should.Throw<ArgumentException>(() => request.Complete(ErasureCdpOutcome.Pending, "{}", Now));
        request.Complete(ErasureCdpOutcome.Cleared, """{"memory_fact":3}""", Now.AddMinutes(2));
        (request.Status, request.Cdp, request.CompletedAt, request.RetryAt).ShouldBe((ErasureStatus.Completed, ErasureCdpOutcome.Cleared, Now.AddMinutes(2), null));

        request.Rearm(Now.AddHours(1));
        request.RetryAt.ShouldBeNull("a completed request is never published again");
        Should.Throw<InvalidOperationException>(() => request.Complete(ErasureCdpOutcome.Cleared, "{}", Now));
        Should.Throw<InvalidOperationException>(() => request.CdpFailed("event: x", Now));
    }

    [Fact]
    public void Guest_erasure_goes_active_to_erasing_to_erased()
    {
        var guest = new Guest(Guid.NewGuid(), Guid.NewGuid(), Now);

        Should.Throw<InvalidOperationException>(guest.CompleteErasure);
        guest.BeginErasure();
        guest.Status.ShouldBe(GuestStatus.Erasing);
        guest.CompleteErasure();
        guest.Status.ShouldBe(GuestStatus.Erased);
        Should.Throw<InvalidOperationException>(guest.BeginErasure);
    }

    [Fact]
    public void Guest_merge_requires_an_active_guest_and_another_target()
    {
        var guest = new Guest(Guid.NewGuid(), Guid.NewGuid(), Now);
        var target = Guid.NewGuid();

        Should.Throw<InvalidOperationException>(() => guest.MergeInto(guest.Id));
        guest.MergeInto(target);
        guest.MergedInto.ShouldBe(target);

        guest.BeginErasure();
        Should.Throw<InvalidOperationException>(() => guest.MergeInto(Guid.NewGuid()));
    }

    [Fact]
    public void Guest_last_seen_only_moves_forward()
    {
        var guest = new Guest(Guid.NewGuid(), Guid.NewGuid(), Now);

        guest.MarkSeen(Now.AddHours(1));
        guest.MarkSeen(Now.AddMinutes(5));

        guest.LastSeenAt.ShouldBe(Now.AddHours(1));
    }

    [Fact]
    public void Consent_keeps_the_newest_decision()
    {
        var consent = new Consent(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ConsentPurpose.Profiling, granted: true, "cmp", Now);

        consent.Record(granted: false, "api", Now.AddMinutes(-1));
        consent.Granted.ShouldBeTrue();

        consent.Record(granted: false, "api", Now.AddMinutes(1));
        consent.Granted.ShouldBeFalse();
        consent.Source.ShouldBe("api");
    }

    [Theory]
    [InlineData(SignalKind.Chat, ExtractionState.Pending)]
    [InlineData(SignalKind.Review, ExtractionState.Pending)]
    [InlineData(SignalKind.SupportNote, ExtractionState.Pending)]
    [InlineData(SignalKind.View, ExtractionState.NotApplicable)]
    [InlineData(SignalKind.Order, ExtractionState.NotApplicable)]
    public void Only_text_signals_enter_extraction(SignalKind kind, ExtractionState expected)
    {
        var signal = new Signal(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), kind, "evt", "api", "{}", Now, Now);

        signal.ExtractionState.ShouldBe(expected);
        if (!kind.IsText())
        {
            Should.Throw<InvalidOperationException>(() => signal.SetExtractionState(ExtractionState.Pending));
        }
    }

    [Fact]
    public void Tenant_context_can_be_set_once_per_scope()
    {
        var context = new TenantContext();
        var tenant = Guid.NewGuid();

        context.TenantId.ShouldBeNull();
        context.SetTenant(tenant);
        context.SetTenant(tenant);
        context.TenantId.ShouldBe(tenant);
        Should.Throw<InvalidOperationException>(() => context.SetTenant(Guid.NewGuid()));
        Should.Throw<ArgumentException>(() => new TenantContext().SetTenant(Guid.Empty));
    }
}
