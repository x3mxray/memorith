using Memorith.Admin.Guests;
using Memorith.Core.Memory;
using Shouldly;

namespace Memorith.Admin.Tests;

public sealed class AdminFactInputTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_valid_input_becomes_an_explicit_fact_with_a_json_string_value_and_emails_redacted()
    {
        var (fact, problem) = GuestFactActions.Validate(new AdminFactInput
        {
            Type = FactType.Preference,
            Subject = " seat ",
            Predicate = "prefers",
            Value = "aisle",
            Text = "Prefers aisle seats, says jane@example.com",
            Confidence = 0.8,
        }, Now);

        problem.ShouldBeNull();
        fact.ShouldNotBeNull();
        fact.Subject.ShouldBe("seat");
        fact.Value.ShouldBe("\"aisle\"");
        fact.Text.ShouldNotContain("jane@example.com");
        fact.Confidence.ShouldBe(0.8);
    }

    [Fact]
    public void Missing_fields_a_bad_confidence_and_a_past_expiry_are_all_reported()
    {
        var (fact, problem) = GuestFactActions.Validate(new AdminFactInput { Confidence = 1.5, ExpiresAt = Now.AddDays(-1) }, Now);

        fact.ShouldBeNull();
        problem.ShouldNotBeNull();
        foreach (var expected in new[] { "Subject is required", "Predicate is required", "Value is required", "Text is required", "Confidence", "Expires at" })
        {
            problem.ShouldContain(expected);
        }
    }
}
