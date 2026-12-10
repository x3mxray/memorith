using Memorith.Admin.Guests;
using Shouldly;

namespace Memorith.Admin.Tests;

public sealed class PiiMaskerTests
{
    [Theory]
    [InlineData("5f0c7a2e-1d4e-4b7a-9c1d-0e2f3a4b5c9b", "5f0c…9b")]
    [InlineData("3f2a9c1e5b7d4f6a8c0e2b4d6f8a0c2e4b6d8f0a2c4e6b8d0f2a4c6e8b0d2f4a", "3f2a…4a")]
    [InlineData("short-id", PiiMasker.MaskedIdentifier)]
    [InlineData("", "")]
    public void Masking_keeps_only_the_ends_of_an_identifier(string value, string expected) =>
        PiiMasker.Masking.Identifier(value).ShouldBe(expected);

    [Fact]
    public void Masking_replaces_emails_and_phone_numbers_in_free_text()
    {
        var masked = PiiMasker.Masking.Text("Write to jane.doe@example.com or call +44 20 7946 0958 about the trip on 2026-12-10, budget 1500");

        masked.ShouldNotContain("jane.doe@example.com");
        masked.ShouldNotContain("7946");
        masked.ShouldContain("[email]");
        masked.ShouldContain(PiiMasker.MaskedPhone);
        masked.ShouldContain("2026-12-10", customMessage: "dates stay readable");
        masked.ShouldContain("1500", customMessage: "prices stay readable");
    }

    [Fact]
    public void Without_masking_everything_is_shown_as_stored()
    {
        PiiMasker.None.Identifier("5f0c7a2e-1d4e-4b7a-9c1d-0e2f3a4b5c9b").ShouldBe("5f0c7a2e-1d4e-4b7a-9c1d-0e2f3a4b5c9b");
        PiiMasker.None.Text("call +44 20 7946 0958").ShouldBe("call +44 20 7946 0958");
    }

    [Fact]
    public void Only_editors_see_unmasked_data()
    {
        PiiMasker.For(canEdit: true).IsMasking.ShouldBeFalse();
        PiiMasker.For(canEdit: false).IsMasking.ShouldBeTrue();
    }
}
