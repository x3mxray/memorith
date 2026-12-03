using Memorith.Core.Ai;
using Memorith.Core.Behaviour;
using Memorith.Core.Memory;
using Memorith.Core.Messages;
using Memorith.Core.Recommendations;
using Memorith.Core.Verticals;
using Memorith.IntegrationTests.Persistence;
using Memorith.TestKit;
using Shouldly;

namespace Memorith.IntegrationTests.Profiles;

/// <summary>
/// The Recommendation role's profile update end to end on Postgres and Wolverine (T3.1): <c>MemoryChanged</c> →
/// <c>guest_profile</c>, read back through <see cref="IGuestProfileStore"/>. Embeddings come from the TestKit fake.
/// </summary>
public class GuestProfileBuilderTests(PostgresFixture postgres)
{
    [Fact]
    public async Task An_unchanged_memory_makes_no_embedding_call()
    {
        await using var host = await ProfileTestHost.StartAsync(postgres);
        var (tenantId, guestId) = await host.SeedGuestAsync("unchanged");
        var nike = await host.SeedFactAsync(tenantId, guestId, "brand", "prefers", "nike", "Prefers Nike running shoes");
        await host.SeedAggregateAsync(tenantId, guestId, AffinityDimension.Category, "running", 10);

        (await host.ChangeAndWaitAsync(tenantId, guestId, 1)).ShouldBe("built");
        host.Embeddings.CallCount.ShouldBe(1);

        var profile = (await host.ProfileAsync(tenantId, guestId)).ShouldNotBeNull();
        profile.GuestId.ShouldBe(guestId);
        profile.Embedding.Length.ShouldBe(MemoryFact.EmbeddingDimensions);
        profile.ProfileHash.ShouldNotBeNullOrEmpty();
        profile.TopAffinities.ShouldContain(new Affinity(ProductFields.Brand, "nike", 0.9, AffinityOrigin.Fact, null, nike.Id));
        profile.TopAffinities.ShouldContain(a => a.Field == ProductFields.Category && a.Value == "running" && a.Origin == AffinityOrigin.Behaviour);

        // The halfvec round trip keeps the fake's unit vector to half precision.
        var row = (await host.RowAsync(tenantId, guestId)).ShouldNotBeNull();
        var expected = FakeEmbeddingGenerator.Vector(
            "What the shopper told us:\n- Prefers Nike running shoes\nCategories they engage with most: running", MemoryFact.EmbeddingDimensions);
        row.ProfileTextHash.ShouldBe(GuestProfileComposer.Sha256("What the shopper told us:\n- Prefers Nike running shoes\nCategories they engage with most: running"));
        for (var i = 0; i < expected.Length; i++)
        {
            profile.Embedding.Span[i].ShouldBe(expected[i], 0.001f);
        }

        // Same memory again (a redelivery, or a change that does not touch the profile): no embedding call, no write.
        (await host.ChangeAndWaitAsync(tenantId, guestId, 2, MemoryChangeSource.Behaviour)).ShouldBe("unchanged");
        (await host.ChangeAndWaitAsync(tenantId, guestId, 3, MemoryChangeSource.Expiry)).ShouldBe("unchanged");
        host.Embeddings.CallCount.ShouldBe(1);
        var again = (await host.ProfileAsync(tenantId, guestId)).ShouldNotBeNull();
        again.ProfileHash.ShouldBe(profile.ProfileHash);
        again.UpdatedAt.ShouldBe(profile.UpdatedAt);
    }

    [Fact]
    public async Task A_new_exclusion_fact_shows_up_in_filters()
    {
        await using var host = await ProfileTestHost.StartAsync(postgres);
        var (tenantId, guestId) = await host.SeedGuestAsync("exclusion");
        await host.SeedFactAsync(tenantId, guestId, "brand", "prefers", "nike", "Prefers Nike");
        await host.ChangeAndWaitAsync(tenantId, guestId, 1);
        var before = (await host.ProfileAsync(tenantId, guestId)).ShouldNotBeNull();
        before.Filters.Exclusions.ShouldBeEmpty();

        var leather = await host.SeedFactAsync(tenantId, guestId, "material", "avoids", "leather", "Avoids leather");
        (await host.ChangeAndWaitAsync(tenantId, guestId, 2)).ShouldBe("built");

        var after = (await host.ProfileAsync(tenantId, guestId)).ShouldNotBeNull();
        after.Filters.Exclusions.ShouldBe([new Exclusion("material", "leather", leather.Id)]);
        after.ProfileHash.ShouldNotBe(before.ProfileHash);

        // A negative fact is a filter, not part of the embedded text, so the embedding is reused.
        host.Embeddings.CallCount.ShouldBe(1);
        after.Embedding.ToArray().ShouldBe(before.Embedding.ToArray());
    }

    [Fact]
    public async Task Fired_fact_rules_are_stored_with_the_profile_and_follow_the_facts()
    {
        await using var host = await ProfileTestHost.StartAsync(postgres, new Dictionary<string, string?> { ["Vertical:Pack"] = "travel" });
        var (tenantId, guestId) = await host.SeedGuestAsync("rules");
        var family = await host.SeedFactAsync(tenantId, guestId, "travel_party", "is", "family 2+2", "Travels as a family of four");
        var diet = await host.SeedFactAsync(tenantId, guestId, "diet", "is", "vegetarian", "Her husband is vegetarian", about: FactAbout.Companion, aboutRelation: "Partner");
        (await host.ChangeAndWaitAsync(tenantId, guestId, 1)).ShouldBe("built");

        var profile = (await host.ProfileAsync(tenantId, guestId)).ShouldNotBeNull();
        profile.Filters.Rules.Select(r => r.RuleId).ShouldBe(["family-party", "vegetarian-diet"]);
        var veg = profile.Filters.Rules[1];
        veg.FactIds.ShouldBe([diet.Id]);
        veg.Effects.ShouldHaveSingleItem().ShouldBe(veg.Effects[0] with { Type = FactRuleEffectType.Boost, Attribute = "vegetarianFriendly", Value = "true" });
        veg.Effects[0].Kinds.ShouldBe(["hotel"]);
        profile.Filters.Exclusions.ShouldBeEmpty("a companion's diet is never the guest's own filter");

        var stored = await host.FactAsync(tenantId, diet.Id);
        (stored.About, stored.AboutRelation).ShouldBe((FactAbout.Companion, "partner"));

        // The family changes plans: the family rule stops firing and the profile hash changes.
        await host.EraseFactAsync(tenantId, family.Id);
        (await host.ChangeAndWaitAsync(tenantId, guestId, 2)).ShouldBe("built");
        var after = (await host.ProfileAsync(tenantId, guestId)).ShouldNotBeNull();
        after.Filters.Rules.Select(r => r.RuleId).ShouldBe(["vegetarian-diet"]);
        after.ProfileHash.ShouldNotBe(profile.ProfileHash);
    }

    [Fact]
    public async Task An_erased_fact_disappears_from_the_profile()
    {
        await using var host = await ProfileTestHost.StartAsync(postgres);
        var (tenantId, guestId) = await host.SeedGuestAsync("erased");
        var nike = await host.SeedFactAsync(tenantId, guestId, "brand", "prefers", "nike", "Prefers Nike");
        var wool = await host.SeedFactAsync(tenantId, guestId, "material", "avoids", "wool", "Avoids wool");
        await host.SeedFactAsync(tenantId, guestId, "colour", "prefers", "black", "Prefers black sneakers");
        await host.ChangeAndWaitAsync(tenantId, guestId, 1);
        var before = (await host.ProfileAsync(tenantId, guestId)).ShouldNotBeNull();
        before.TopAffinities.ShouldContain(a => a.FactId == nike.Id);
        before.Filters.Exclusions.ShouldContain(e => e.FactId == wool.Id);

        await host.EraseFactAsync(tenantId, nike.Id);
        await host.EraseFactAsync(tenantId, wool.Id);
        (await host.ChangeAndWaitAsync(tenantId, guestId, 2, MemoryChangeSource.Explicit)).ShouldBe("built");

        var after = (await host.ProfileAsync(tenantId, guestId)).ShouldNotBeNull();
        after.TopAffinities.ShouldNotContain(a => a.FactId == nike.Id || a.Value == "nike");
        after.Filters.Exclusions.ShouldBeEmpty();
        host.Embeddings.CallCount.ShouldBe(2, "the text lost the erased fact, so it is embedded again");
        var row = (await host.RowAsync(tenantId, guestId)).ShouldNotBeNull();
        row.ProfileTextHash.ShouldBe(GuestProfileComposer.Sha256("What the shopper told us:\n- Prefers black sneakers"));
    }

    [Fact]
    public async Task Orders_become_already_bought_and_a_guest_with_nothing_left_loses_the_profile()
    {
        await using var host = await ProfileTestHost.StartAsync(postgres);
        var (tenantId, guestId) = await host.SeedGuestAsync("orders");
        await host.SeedOrderAsync(tenantId, guestId, DateTimeOffset.UtcNow.AddDays(-3), "SKU-1", "SKU-2");
        await host.SeedOrderAsync(tenantId, guestId, DateTimeOffset.UtcNow.AddDays(-400), "SKU-OLD");

        (await host.ChangeAndWaitAsync(tenantId, guestId, 1, MemoryChangeSource.Behaviour)).ShouldBe("built");
        var profile = (await host.ProfileAsync(tenantId, guestId)).ShouldNotBeNull();
        profile.Filters.AlreadyBought.ShouldBe(["SKU-1", "SKU-2"]);
        profile.HasEmbedding.ShouldBeFalse("there is no text to embed");
        host.Embeddings.CallCount.ShouldBe(0);

        await host.RefuseConsentAsync(tenantId, guestId);
        (await host.ChangeAndWaitAsync(tenantId, guestId, 2)).ShouldBe("no_consent");
        (await host.ProfileAsync(tenantId, guestId)).ShouldBeNull();
    }

    [Fact]
    public async Task Budget_exceeded_keeps_the_old_embedding_updates_the_filters_and_retries_later()
    {
        await using var host = await ProfileTestHost.StartAsync(postgres);
        var (tenantId, guestId) = await host.SeedGuestAsync("budget");
        await host.SeedFactAsync(tenantId, guestId, "brand", "prefers", "nike", "Prefers Nike");
        await host.ChangeAndWaitAsync(tenantId, guestId, 1);
        var before = (await host.ProfileAsync(tenantId, guestId)).ShouldNotBeNull();

        host.Embeddings.Throw(new BudgetExceededException(tenantId.ToString(), DateOnly.FromDateTime(DateTime.UtcNow), 5_000_000, 5_000_000));
        await host.SeedFactAsync(tenantId, guestId, "colour", "prefers", "black", "Prefers black sneakers");
        var leather = await host.SeedFactAsync(tenantId, guestId, "material", "avoids", "leather", "Avoids leather");
        (await host.ChangeAndWaitAsync(tenantId, guestId, 2)).ShouldBe("built");

        // Deferred: filters already apply, the embedding is the old one, and a retry is scheduled.
        var deferred = (await host.ProfileAsync(tenantId, guestId)).ShouldNotBeNull();
        deferred.Filters.Exclusions.ShouldBe([new Exclusion("material", "leather", leather.Id)]);
        deferred.Embedding.ToArray().ShouldBe(before.Embedding.ToArray());
        (await host.RowAsync(tenantId, guestId)).ShouldNotBeNull().EmbeddingDueAt.ShouldNotBeNull();

        // The timer (retry delay 1 s in the test host) publishes GuestProfileRefreshDue; the retry embeds the new text.
        var refresh = await host.Builds.WaitForBuildAsync(guestId, 3);
        refresh.ShouldBe(("built", "refresh"));
        host.Embeddings.CallCount.ShouldBe(3);
        var row = (await host.RowAsync(tenantId, guestId)).ShouldNotBeNull();
        row.EmbeddingDueAt.ShouldBeNull();
        row.ProfileTextHash.ShouldBe(GuestProfileComposer.Sha256("What the shopper told us:\n- Prefers Nike\n- Prefers black sneakers"));
        var refreshed = (await host.ProfileAsync(tenantId, guestId)).ShouldNotBeNull();
        refreshed.Embedding.ToArray().ShouldNotBe(before.Embedding.ToArray());
        refreshed.Filters.Exclusions.ShouldBe(deferred.Filters.Exclusions);
    }

    [Fact]
    public async Task The_store_reads_only_the_requested_tenant()
    {
        await using var host = await ProfileTestHost.StartAsync(postgres);
        var (tenantId, guestId) = await host.SeedGuestAsync("isolation-a");
        var (otherTenant, _) = await host.SeedGuestAsync("isolation-b");
        await host.SeedFactAsync(tenantId, guestId, "brand", "prefers", "nike", "Prefers Nike");
        await host.ChangeAndWaitAsync(tenantId, guestId, 1);

        (await host.ProfileAsync(tenantId, guestId)).ShouldNotBeNull();
        (await host.ProfileAsync(otherTenant, guestId)).ShouldBeNull("another tenant's id never finds the row");
        (await host.ProfileAsync(tenantId, guestId, scopeTenant: otherTenant)).ShouldBeNull("the tenant filter applies too");
        (await host.ProfileAsync(tenantId, Guid.CreateVersion7())).ShouldBeNull();
    }
}
