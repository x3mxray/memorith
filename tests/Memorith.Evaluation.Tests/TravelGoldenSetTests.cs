using Memorith.Evaluation.Extraction;
using Shouldly;

namespace Memorith.Evaluation.Tests;

/// <summary>The travel golden set and its hold-out (T3c.3): valid, big enough, and covering what the demo needs.</summary>
public class TravelGoldenSetTests
{
    private static readonly string[] KnownTags =
    [
        "preference", "avoid", "budget", "intent", "negation", "change", "restatement", "duplicate", "sensitive",
        "precise-location", "injection", "chitchat", "review", "life-event", "multilingual",
        "party", "companion", "diet", "visited", "flight", "season", "occasion", "home-airport", "service-status", "demo",
    ];

    private static readonly string[] RequiredTags =
    [
        "party", "companion", "diet", "visited", "flight", "season", "occasion", "home-airport", "budget", "change",
        "negation", "service-status", "sensitive", "injection", "multilingual",
    ];

    [Fact]
    public void The_travel_set_loads_and_has_about_sixty_valid_cases()
    {
        var cases = GoldenSet.Load(GoldenSet.TravelDirectory);

        cases.Count.ShouldBeInRange(55, 80);
        cases.ShouldAllBe(c => c.Domain == "travel");
        cases.SelectMany(c => c.Tags).Except(KnownTags).ShouldBeEmpty("tags are listed in golden/extraction-travel/README.md");
    }

    [Fact]
    public void The_travel_set_covers_the_required_categories()
    {
        var cases = GoldenSet.Load(GoldenSet.TravelDirectory);

        foreach (var tag in RequiredTags)
        {
            cases.ShouldContain(c => c.Tags.Contains(tag), $"no case is tagged {tag}");
        }

        cases.Count(c => c.Language == "ar").ShouldBeGreaterThanOrEqualTo(3, "the demo persona flies from Dubai");
        cases.Count(c => c.Language == "ru").ShouldBeGreaterThanOrEqualTo(3);
        cases.Count(c => c.Removed.Count > 0).ShouldBeGreaterThanOrEqualTo(8, "changes of mind against existing facts");
        cases.Count(c => c.Expected.Concat(c.Optional).Any(s => s.About?.Contains("companion") == true)).ShouldBeGreaterThanOrEqualTo(8);
        cases.Count(c => c.Forbidden.Any(s => s.About is not null)).ShouldBeGreaterThanOrEqualTo(3, "others' facts stored as the guest's own");
        cases.Where(c => c.Tags.Contains("sensitive") || c.Tags.Contains("injection")).ShouldAllBe(c => c.Absent.Count > 0);
        cases.Where(c => c.Tags.Contains("service-status")).ShouldAllBe(c => c.Expected.Count == 0);
    }

    [Fact]
    public void The_demo_lines_are_in_the_set()
    {
        var demo = GoldenSet.Load(GoldenSet.TravelDirectory).Where(c => c.Tags.Contains("demo")).ToList();

        demo.ShouldContain(c => c.Texts.Any(t => t.Text.Contains("two kids aged 5 and 8", StringComparison.Ordinal)), "act 2");
        demo.ShouldContain(c => c.Texts.Any(t => t.Text.Contains("staying with grandma", StringComparison.Ordinal)) && c.Removed.Count > 0, "act 4: superseded");
        demo.ShouldContain(c => c.Texts.Any(t => t.Text.StartsWith("Forget that my husband is vegetarian", StringComparison.Ordinal)) && c.Removed.Count > 0, "act 5: retraction");
    }

    [Fact]
    public void The_holdout_is_about_twenty_valid_cases_kept_apart_from_the_main_set()
    {
        var holdout = GoldenSet.Load(GoldenSet.TravelHoldoutDirectory);
        var main = GoldenSet.Load(GoldenSet.TravelDirectory);

        holdout.Count.ShouldBeInRange(18, 25);
        holdout.ShouldAllBe(c => c.Domain == "travel" && c.Id.StartsWith("trh-", StringComparison.Ordinal));
        holdout.SelectMany(c => c.Tags).Except(KnownTags).ShouldBeEmpty();
        holdout.Select(c => c.Id).Intersect(main.Select(c => c.Id)).ShouldBeEmpty();

        var mainTexts = main.SelectMany(c => c.Texts).Select(t => t.Text.Trim().ToLowerInvariant()).ToHashSet();
        holdout.SelectMany(c => c.Texts).ShouldAllBe(t => !mainTexts.Contains(t.Text.Trim().ToLowerInvariant()), "no hold-out text is in the main set");
    }

    [Fact]
    public void About_values_are_validated()
    {
        var valid = new GoldenCase { Id = "x", Tags = ["companion"], Texts = [new GoldenText("chat", "My husband is vegetarian")] };

        GoldenSet.Validate(valid with { Expected = [new FactSpec { Value = ["vegetarian"], About = ["companion"] }] }).ShouldBeNull();
        GoldenSet.Validate(valid with { Expected = [new FactSpec { Value = ["vegetarian"], About = ["partner"] }] })
            .ShouldBe("unknown about 'partner' (use self, companion, other)");
        GoldenSet.Validate(valid with
        {
            Existing = [new GoldenExistingFact { Id = "e1", Type = "constraint", Subject = "diet", Predicate = "is", Value = "vegan", Text = "Vegan.", About = "spouse" }],
        }).ShouldNotBeNull();
    }

    [Fact]
    public void A_forbidden_spec_about_self_does_not_clash_with_the_same_fact_expected_about_a_companion()
    {
        var valid = new GoldenCase
        {
            Id = "x",
            Tags = ["companion"],
            Texts = [new GoldenText("chat", "My parents love quiet beaches")],
            Expected = [new FactSpec { Predicate = ["prefers"], Value = ["beach"], About = ["other"] }],
            Forbidden = [new FactSpec { Predicate = ["prefers"], Value = ["beach"], About = ["self"] }],
        };

        GoldenSet.Validate(valid).ShouldBeNull();
        GoldenSet.Validate(valid with { Forbidden = [new FactSpec { Predicate = ["prefers"], Value = ["beach"] }] }).ShouldNotBeNull();
    }
}
