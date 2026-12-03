using Memorith.Core.Cdp;
using Shouldly;

namespace Memorith.Core.Tests.Cdp;

/// <summary>CDP's data-extension key and value rules (Guest REST API v2.1, checked 2026-12-03).</summary>
public class CdpKeysTests
{
    [Theory]
    [InlineData("memoryTravelParty", true)]
    [InlineData("memory2", true)]
    [InlineData("vipMember", true)]
    [InlineData("memory_travelParty", false)]
    [InlineData("memory-diet", false)]
    [InlineData("MemoryDiet", false)]
    [InlineData("2memory", false)]
    [InlineData("memoryDiät", false)]
    [InlineData("name", false)]
    [InlineData("ref", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Keys_are_alphanumeric_camelCase_and_not_reserved(string? key, bool valid) => CdpKeys.IsValid(key).ShouldBe(valid);

    [Fact]
    public void Values_are_flat_primitives()
    {
        CdpKeys.IsValidValue("family").ShouldBeTrue();
        CdpKeys.IsValidValue(true).ShouldBeTrue();
        CdpKeys.IsValidValue(2).ShouldBeTrue();
        CdpKeys.IsValidValue(2L).ShouldBeTrue();
        CdpKeys.IsValidValue(99.9).ShouldBeTrue();
        CdpKeys.IsValidValue(99.9m).ShouldBeTrue();
        CdpKeys.IsValidValue(double.NaN).ShouldBeFalse();
        CdpKeys.IsValidValue(null).ShouldBeFalse();
        CdpKeys.IsValidValue(new[] { "a" }).ShouldBeFalse();
        CdpKeys.IsValidValue(DateTimeOffset.UnixEpoch).ShouldBeFalse("dates go as ISO strings");
    }

    [Theory]
    [InlineData("memory", "travelParty", "memoryTravelParty")]
    [InlineData("memory", "diet", "memoryDiet")]
    [InlineData("", "diet", "diet")]
    public void A_trait_key_is_the_prefix_plus_the_name_in_camelCase(string prefix, string name, string expected)
    {
        var key = CdpKeys.Compose(prefix, name);

        key.ShouldBe(expected);
        CdpKeys.IsValid(key).ShouldBeTrue();
    }
}
