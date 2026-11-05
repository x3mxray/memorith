using Memorith.Core.Guests;
using Memorith.Core.Signals;
using Memorith.Core.Tenancy;
using Shouldly;

namespace Memorith.Core.Tests;

public class DomainModelTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);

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
    public void Email_identities_are_stored_as_normalized_sha256_hashes()
    {
        var link = IdentityLink.ForEmail(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "  Shopper@Example.COM ", Now);

        link.Kind.ShouldBe(IdentityKind.EmailSha256);
        link.Value.ShouldBe("a85e9ca18f34935ab9b0381b25bfad2455444112b0149270fd88e3da172fe196");
        EmailHash.IsHash(link.Value).ShouldBeTrue();
    }

    [Fact]
    public void A_plain_email_cannot_be_stored_as_an_email_identity()
    {
        Should.Throw<ArgumentException>(() =>
            new IdentityLink(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), IdentityKind.EmailSha256, "shopper@example.com", Now));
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
