using Memorith.Evaluation.Extraction;
using Shouldly;

namespace Memorith.Evaluation.Tests;

public class GoldenSetTests
{
    private static readonly string[] KnownTags =
    [
        "preference", "avoid", "size", "budget", "intent", "gifting", "negation", "change", "restatement", "duplicate",
        "example-copy", "sensitive", "precise-location", "injection", "chitchat", "review", "life-event", "multilingual",
    ];

    [Fact]
    public void The_golden_set_loads_and_is_about_a_hundred_valid_cases()
    {
        var cases = GoldenSet.Load(GoldenSet.DefaultDirectory);

        cases.Count.ShouldBeInRange(95, 130);
        cases.Select(c => c.Id).ShouldBeUnique();
        cases.SelectMany(c => c.Tags).Except(KnownTags).ShouldBeEmpty("tags are listed in golden/extraction/README.md");
    }

    [Fact]
    public void The_golden_set_covers_the_required_categories()
    {
        var cases = GoldenSet.Load(GoldenSet.DefaultDirectory);

        foreach (var tag in KnownTags)
        {
            cases.ShouldContain(c => c.Tags.Contains(tag), $"no case is tagged {tag}");
        }

        cases.Select(c => c.Domain).Distinct().ShouldBe(["fragrance", "apparel", "shoes", "electronics", "general"], ignoreOrder: true);
        cases.Count(c => c.Language == "ar").ShouldBeGreaterThanOrEqualTo(3);
        cases.Count(c => c.Language == "ru").ShouldBeGreaterThanOrEqualTo(3);
        cases.Count(c => c.Domain == "fragrance").ShouldBeGreaterThanOrEqualTo(30, "the first client sells perfume and oud");
        cases.Count(c => c.Removed.Count > 0).ShouldBeGreaterThanOrEqualTo(8, "changes of mind against existing facts");
        cases.Where(c => c.Tags.Contains("sensitive") || c.Tags.Contains("injection")).ShouldAllBe(c => c.Absent.Count > 0 || c.Expected.Count == 0);
    }

    [Theory]
    [InlineData("frag-*", "frag-")]
    [InlineData("shoes", "shoe-")]
    [InlineData("ml-ru-00?", "ml-ru-")]
    public void A_filter_matches_file_names_or_case_ids(string filter, string prefix)
    {
        var cases = GoldenSet.Load(GoldenSet.DefaultDirectory, filter);

        cases.ShouldNotBeEmpty();
        cases.ShouldAllBe(c => c.Id.StartsWith(prefix, StringComparison.Ordinal));
    }

    [Fact]
    public void Invalid_cases_are_reported()
    {
        var valid = new GoldenCase { Id = "x", Tags = ["preference"], Texts = [new GoldenText("chat", "I like oud")] };

        GoldenSet.Validate(valid).ShouldBeNull();
        GoldenSet.Validate(valid with { Texts = [] }).ShouldNotBeNull();
        GoldenSet.Validate(valid with { Texts = [new GoldenText("email", "hi there you")] }).ShouldNotBeNull();
        GoldenSet.Validate(valid with { Tags = [] }).ShouldNotBeNull();
        GoldenSet.Validate(valid with { Removed = ["e9"] }).ShouldNotBeNull();
        GoldenSet.Validate(valid with { Absent = ["(unclosed"] }).ShouldNotBeNull();
        GoldenSet.Validate(valid with { Expected = [new FactSpec()] }).ShouldNotBeNull();
        GoldenSet.Validate(valid with
        {
            Expected = [new FactSpec { Predicate = ["prefers"], Value = ["oud"] }],
            Forbidden = [new FactSpec { Predicate = ["prefers"], Value = ["oud"] }],
        }).ShouldNotBeNull();
    }

    [Fact]
    public void A_missing_directory_or_a_broken_file_fails_loudly()
    {
        var directory = Directory.CreateTempSubdirectory("golden-").FullName;
        try
        {
            Should.Throw<InvalidDataException>(() => GoldenSet.Load(directory));
            File.WriteAllText(Path.Combine(directory, "bad.json"), "{\"cases\": [{\"id\": \"a\", \"unknown\": 1}]}");
            Should.Throw<InvalidDataException>(() => GoldenSet.Load(directory));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
