using Memorith.Core.Memory;
using Memorith.Core.Recommendations;
using Memorith.Core.Verticals;
using Memorith.TestKit.Verticals;
using Shouldly;

namespace Memorith.Core.Tests.Verticals;

public class PredicateVocabularyTests
{
    private static readonly PredicateVocabulary Vocabulary = new(
    [
        new PredicateDefinition("is", PredicateSemantics.State),
        new PredicateDefinition("Prefers", PredicateSemantics.Positive),
        new PredicateDefinition("never-books", PredicateSemantics.Negative),
        new PredicateDefinition("likes", PredicateSemantics.Positive, Extract: false),
    ]);

    [Fact]
    public void Names_are_normalized_and_sorted()
    {
        Vocabulary.All.Select(p => p.Name).ShouldBe(["is", "likes", "never_books", "prefers"]);
        Vocabulary.Extractable.ShouldBe(["is", "never_books", "prefers"]);
        Vocabulary.IsNegative(" Never Books ").ShouldBeTrue();
    }

    [Fact]
    public void An_unknown_predicate_is_neutral()
    {
        Vocabulary.Contains("owns").ShouldBeFalse();
        Vocabulary.SemanticsOf("owns").ShouldBe(PredicateSemantics.Neutral);
        PredicateVocabulary.Empty.IsPositive("prefers").ShouldBeFalse();
    }

    [Fact]
    public void Positive_and_negative_are_opposite()
    {
        Vocabulary.AreOpposite("prefers", "never_books").ShouldBeTrue();
        Vocabulary.AreOpposite("never_books", "likes").ShouldBeTrue();
        Vocabulary.AreOpposite("prefers", "likes").ShouldBeFalse();
        Vocabulary.AreOpposite("is", "never_books").ShouldBeFalse();
    }

    [Fact]
    public void A_predicate_listed_twice_is_rejected() =>
        Should.Throw<ArgumentException>(() => new PredicateVocabulary(
            [new PredicateDefinition("shops_for", PredicateSemantics.Neutral), new PredicateDefinition("shops-for", PredicateSemantics.Positive)]));

    [Fact]
    public void The_write_cycle_takes_single_valued_predicates_from_the_pack()
    {
        var known = Fact("travel_party", "is", "family");
        var candidate = new FactCandidate(FactType.Attribute, "travel_party", "is", "\"couple\"", "Travels as a couple", 0.9, null, false, []);

        FactDecisionRules.Decide(candidate, [known], [], new FactSimilarityThresholds(), TestVerticals.Travel.Predicates)
            .Action.ShouldBe(FactAction.Update);
        FactDecisionRules.Decide(candidate, [known], [], new FactSimilarityThresholds(), PredicateVocabulary.Empty)
            .Action.ShouldBe(FactAction.Add);
    }

    [Fact]
    public void Without_a_pack_the_composer_knows_no_exclusions_budgets_or_sizes()
    {
        var facts = new[]
        {
            Fact("material", "avoids", "leather"),
            Fact("budget", "is", "under 100 eur"),
            Fact("shoe_size", "is", "eu 43"),
        };

        var bare = GuestProfileComposer.Compose(facts, [], [], DateTimeOffset.UtcNow, ProfileCompositionSettings.Default);
        bare.Filters.Exclusions.ShouldBeEmpty();
        bare.Filters.Budget.ShouldBeNull();
        bare.Filters.Sizes.ShouldBeEmpty();

        var retail = GuestProfileComposer.Compose(facts, [], [], DateTimeOffset.UtcNow, ProfileCompositionSettings.Default.WithPack(TestVerticals.Retail));
        retail.Filters.Exclusions.ShouldHaveSingleItem().Value.ShouldBe("leather");
        retail.Filters.Budget.ShouldNotBeNull().Max.ShouldBe(100);
        retail.Filters.Sizes.Select(s => s.Value).ShouldBe(["43", "eu 43"], ignoreOrder: true);

        // Travel: budget on, sizes off.
        var travel = GuestProfileComposer.Compose(facts, [], [], DateTimeOffset.UtcNow, ProfileCompositionSettings.Default.WithPack(TestVerticals.Travel));
        travel.Filters.Budget.ShouldNotBeNull();
        travel.Filters.Sizes.ShouldBeEmpty();
    }

    private static MemoryFact Fact(string subject, string predicate, string value)
    {
        var at = DateTimeOffset.UtcNow.AddDays(-1);
        var fact = MemoryFact.CreateCandidate(
            Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), FactType.Preference, subject, predicate, $"\"{value}\"",
            $"{subject} {predicate} {value}", 0.9, FactSource.Explicit, at);
        fact.Validate(at);
        fact.Activate(at);
        return fact;
    }
}
