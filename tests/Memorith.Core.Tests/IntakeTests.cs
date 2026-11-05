using System.Text.Json.Nodes;
using Memorith.Core.Access;
using Memorith.Core.Guests;
using Memorith.Core.Intake;
using Shouldly;

namespace Memorith.Core.Tests;

public class EmailScrubberTests
{
    [Fact]
    public void Email_properties_are_replaced_by_their_hash()
    {
        var node = JsonNode.Parse("""{"email":" Jane@Example.com ","billing":{"contactEMail":"jane@example.com"},"productId":"sku-1"}""")!;

        EmailScrubber.Scrub(node);

        var hash = EmailHash.Compute("jane@example.com");
        node["email"].ShouldBeNull();
        node["emailSha256"]!.GetValue<string>().ShouldBe(hash);
        node["billing"]!["contactEMailSha256"]!.GetValue<string>().ShouldBe(hash);
        node["productId"]!.GetValue<string>().ShouldBe("sku-1");
        node.ToJsonString().ShouldNotContain("@");
    }

    [Fact]
    public void Addresses_inside_free_text_and_arrays_are_redacted()
    {
        var node = JsonNode.Parse("""{"note":"write to a.b+c@shop.example.co.uk or call","tags":["x@y.io","plain"],"deep":[{"t":"me@here.org"}]}""")!;

        EmailScrubber.Scrub(node);

        node["note"]!.GetValue<string>().ShouldBe("write to [email] or call");
        node["tags"]![0]!.GetValue<string>().ShouldBe("[email]");
        node["tags"]![1]!.GetValue<string>().ShouldBe("plain");
        node["deep"]![0]!["t"]!.GetValue<string>().ShouldBe("[email]");
    }

    [Fact]
    public void Hashes_and_text_without_addresses_are_kept()
    {
        var hash = EmailHash.Compute("a@b.co");
        var node = JsonNode.Parse($$"""{"emailSha256":"{{hash}}","email":"{{hash}}","text":"price @ 20 EUR"}""")!;

        EmailScrubber.Scrub(node);

        node["emailSha256"]!.GetValue<string>().ShouldBe(hash);
        node["email"]!.GetValue<string>().ShouldBe(hash, "an already hashed value is not hashed again");
        node["text"]!.GetValue<string>().ShouldBe("price @ 20 EUR");
    }
}

public class ApiKeyTests
{
    [Fact]
    public void Generated_keys_are_unique_prefixed_and_hash_to_32_bytes()
    {
        var keys = Enumerable.Range(0, 100).Select(_ => ApiKeys.Generate()).ToList();

        keys.Distinct().Count().ShouldBe(100);
        keys.ShouldAllBe(k => k.StartsWith(ApiKeys.Prefix) && ApiKeys.LooksLikeKey(k));
        ApiKeys.Hash(keys[0]).Length.ShouldBe(ApiKeys.HashLength);
        ApiKeys.Hash(keys[0]).ShouldBe(ApiKeys.Hash(keys[0]));
        ApiKeys.DisplayPrefix(keys[0]).Length.ShouldBe(ApiKeys.DisplayPrefixLength);
        ApiKeys.LooksLikeKey("mk_short").ShouldBeFalse();
        ApiKeys.LooksLikeKey(null).ShouldBeFalse();
    }

    [Fact]
    public void A_client_rejects_unknown_scopes_and_can_be_revoked()
    {
        var key = ApiKeys.Generate();
        Should.Throw<ArgumentException>(() =>
            new ApiClient(Guid.NewGuid(), Guid.NewGuid(), "c", ApiKeys.Hash(key), ApiKeys.DisplayPrefix(key), ["admin:all"], DateTimeOffset.UtcNow));

        var client = new ApiClient(Guid.NewGuid(), Guid.NewGuid(), "c", ApiKeys.Hash(key), ApiKeys.DisplayPrefix(key), [ApiScopes.EventsWrite], DateTimeOffset.UtcNow);
        client.HasScope(ApiScopes.EventsWrite).ShouldBeTrue();
        client.IsActive.ShouldBeTrue();
        client.Revoke(DateTimeOffset.UtcNow);
        client.IsActive.ShouldBeFalse();
    }
}
