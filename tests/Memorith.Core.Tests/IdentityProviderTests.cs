using System.Text.Json;
using Memorith.Core.Guests;
using Shouldly;

namespace Memorith.Core.Tests;

public sealed class IdentityProviderTests
{
    private static readonly IdentityProviderSet Skywings = new(
    [
        new IdentityProvider(new IdentityKind("email"), IdentityHash.Sha256, null),
        new IdentityProvider(new IdentityKind("membershipId"), IdentityHash.None, null),
    ]);

    [Fact]
    public void A_hashed_provider_stores_the_normalized_sha256_of_the_id()
    {
        Skywings.TryGetProvider("email", out var email).ShouldBeTrue();

        var stored = email.StoredValue("  Shopper@Example.COM ");

        stored.ShouldBe("a85e9ca18f34935ab9b0381b25bfad2455444112b0149270fd88e3da172fe196");
        EmailHash.IsHash(stored).ShouldBeTrue();
    }

    [Theory]
    [InlineData("a85e9ca18f34935ab9b0381b25bfad2455444112b0149270fd88e3da172fe196")]
    [InlineData(" A85E9CA18F34935AB9B0381B25BFAD2455444112B0149270FD88E3DA172FE196 ")]
    public void A_hashed_provider_keeps_an_id_that_already_is_the_hash(string sent)
    {
        Skywings.TryGetProvider("email", out var email).ShouldBeTrue();

        email.StoredValue(sent).ShouldBe(email.StoredValue("shopper@example.com"), "a site's own hash matches Memorith's hash of the plain email");
    }

    [Theory]
    [InlineData("a85e9ca18f34935ab9b0381b25bfad2455444112b0149270fd88e3da172fe19")]
    [InlineData("a85e9ca18f34935ab9b0381b25bfad2455444112b0149270fd88e3da172fe196a")]
    [InlineData("g85e9ca18f34935ab9b0381b25bfad2455444112b0149270fd88e3da172fe196")]
    public void A_value_that_is_not_a_sha256_hex_digest_is_hashed(string sent)
    {
        Skywings.TryGetProvider("email", out var email).ShouldBeTrue();

        email.StoredValue(sent).ShouldBe(EmailHash.Compute(sent));
    }

    [Fact]
    public void An_unhashed_provider_stores_the_id_trimmed()
    {
        Skywings.TryGetProvider("membershipId", out var membership).ShouldBeTrue();

        membership.StoredValue(" SW-1042 ").ShouldBe("SW-1042");
    }

    [Theory]
    [InlineData(null, "browser_id")]
    [InlineData("", "browser_id")]
    [InlineData("browser_id", "browser_id")]
    [InlineData("CDP_GUEST_REF", "cdp_guest_ref")]
    [InlineData("membershipid", "membershipId")]
    public void Guest_ref_kinds_resolve_to_built_in_kinds_or_providers_ignoring_case(string? name, string expected)
    {
        Skywings.TryResolveGuestRefKind(name, out var kind, out _).ShouldBeTrue();

        kind.Name.ShouldBe(expected);
    }

    [Fact]
    public void An_unknown_guest_ref_kind_does_not_resolve()
    {
        Skywings.TryResolveGuestRefKind("ordercloud", out _, out _).ShouldBeFalse();
        Skywings.GuestRefKindNames.ShouldBe(["browser_id", "cdp_guest_ref", "email", "membershipId"]);
    }

    [Fact]
    public void A_built_in_kind_cannot_be_a_provider()
    {
        Should.Throw<ArgumentException>(() => new IdentityProviderSet([new IdentityProvider(IdentityKind.BrowserId, IdentityHash.None, null)]));
    }

    [Theory]
    [InlineData("email", true)]
    [InlineData("membershipId", true)]
    [InlineData("loyalty_no2", true)]
    [InlineData("2fa", false)]
    [InlineData("member id", false)]
    [InlineData("member-id", false)]
    [InlineData("", false)]
    public void Kind_names_are_letters_digits_and_underscores(string name, bool valid)
    {
        IdentityKind.IsValidName(name).ShouldBe(valid);
    }

    [Fact]
    public void Kinds_compare_by_name_and_serialize_as_it()
    {
        new IdentityKind("browser_id").ShouldBe(IdentityKind.BrowserId);
        default(IdentityKind).ShouldBe(IdentityKind.BrowserId);
        IdentityKind.CdpGuestRef.IsBuiltIn.ShouldBeTrue();
        new IdentityKind("email").IsBuiltIn.ShouldBeFalse();

        var json = JsonSerializer.Serialize(new IdentityKind("membershipId"));
        json.ShouldBe("\"membershipId\"");
        JsonSerializer.Deserialize<IdentityKind>(json).ShouldBe(new IdentityKind("membershipId"));
    }
}
