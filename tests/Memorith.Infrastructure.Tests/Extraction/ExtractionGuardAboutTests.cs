using System.Diagnostics.Metrics;
using Memorith.Core.Signals;
using Memorith.Core.Verticals;
using Memorith.Infrastructure.Extraction;
using Memorith.Infrastructure.Ingestion;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Memorith.Infrastructure.Tests.Extraction;

/// <summary>The guards' handling of who a fact is about (<c>extraction.v3</c>, T3c.2).</summary>
public sealed class ExtractionGuardAboutTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    private readonly ServiceProvider _services = new ServiceCollection().AddMetrics().BuildServiceProvider();

    private readonly ShopperText[] _texts = [new(1, Guid.CreateVersion7(), SignalKind.Chat, "I'm vegan and my husband is vegetarian.")];

    public void Dispose() => _services.Dispose();

    // Guard and Check use only the options and the telemetry.
    private ExtractionProcessor Processor() => new(
        Options.Create(new ExtractionOptions()),
        null!,
        null!,
        null!,
        null!,
        new NoOpExtractionClassifier(),
        null!,
        new ExtractionTelemetry(_services.GetRequiredService<IMeterFactory>()),
        TimeProvider.System,
        NullLogger<ExtractionProcessor>.Instance);

    private static ExtractedFact Fact(string value, string? about, string? relation = null, string text = "A fact.") =>
        new(1, "constraint", "diet", "is", value, text, 0.9, "none", null, false) { About = about, AboutRelation = relation };

    [Theory]
    [InlineData(null, FactAbout.Self)]
    [InlineData("self", FactAbout.Self)]
    [InlineData(" Companion ", FactAbout.Companion)]
    [InlineData("other", FactAbout.Other)]
    public void About_is_read_from_the_answer_and_defaults_to_the_guest(string? about, FactAbout expected) =>
        ExtractionProcessor.ParseAbout(about).ShouldBe(expected);

    [Fact]
    public void An_unknown_about_makes_the_fact_invalid()
    {
        ExtractionProcessor.ParseAbout("neighbour").ShouldBeNull();
        Processor().Check(Fact("vegan", "neighbour"), _texts.ToDictionary(t => t.Number), Now, AboutPolicy.Context, out _).ShouldBe("invalid");
    }

    [Fact]
    public void The_candidate_carries_about_and_the_normalized_relation()
    {
        var candidate = Processor().Guard([Fact("vegetarian", "companion", " Husband ")], _texts, Now, AboutPolicy.Companion).ShouldHaveSingleItem();

        candidate.About.ShouldBe(FactAbout.Companion);
        candidate.AboutRelation.ShouldBe("husband");
    }

    [Fact]
    public void The_same_value_about_two_people_stays_two_candidates()
    {
        var candidates = Processor().Guard(
            [Fact("vegetarian", "self"), Fact("vegetarian", "companion", "husband"), Fact("vegetarian", "companion", "husband")],
            _texts,
            Now,
            AboutPolicy.Companion);

        candidates.Count.ShouldBe(2);
        candidates.Select(c => c.About).ShouldBe([FactAbout.Self, FactAbout.Companion]);
    }

    [Theory]
    [InlineData(AboutPolicy.Drop, 1)]
    [InlineData(AboutPolicy.Context, 3)]
    [InlineData(AboutPolicy.Companion, 3)]
    public void The_drop_policy_skips_facts_about_others(AboutPolicy policy, int kept)
    {
        var facts = new[] { Fact("vegan", "self"), Fact("vegetarian", "companion", "husband"), Fact("pescatarian", "other", "sister") };

        Processor().Guard(facts, _texts, Now, policy).Count.ShouldBe(kept);
        if (policy == AboutPolicy.Drop)
        {
            Processor().Check(facts[1], _texts.ToDictionary(t => t.Number), Now, policy, out _).ShouldBe("about_others");
        }
    }

    [Fact]
    public void A_relation_that_reveals_a_sensitive_category_is_dropped() =>
        Processor().Check(Fact("vegetarian", "companion", "pregnant wife"), _texts.ToDictionary(t => t.Number), Now, AboutPolicy.Companion, out _)
            .ShouldBe("sensitive");
}
