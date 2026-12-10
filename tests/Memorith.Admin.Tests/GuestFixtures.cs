using Memorith.Admin.Guests;

namespace Memorith.Admin.Tests;

/// <summary>View-model rows for the component tests (synthetic data only).</summary>
internal static class GuestFixtures
{
    public static readonly DateTimeOffset At = new(2026, 12, 1, 10, 30, 0, TimeSpan.Zero);

    public static FactRow Fact(
        string subject = "seat",
        string predicate = "prefers",
        string value = "aisle",
        string text = "Prefers aisle seats",
        string status = "active",
        string about = "self",
        string? aboutRelation = null) =>
        new(
            Guid.NewGuid(), "preference", subject, predicate, value, text, about, aboutRelation, 0.9, "extraction", status,
            At, status == "active" ? null : At.AddDays(1), null, null, At, At);

    public static GuestSummary Summary(params IdentityRow[] identities) =>
        new(Guid.NewGuid(), "active", false, null, At, At.AddHours(2), identities, [new ConsentRow("personalization", true, "cmp", At)], [], 1);
}
