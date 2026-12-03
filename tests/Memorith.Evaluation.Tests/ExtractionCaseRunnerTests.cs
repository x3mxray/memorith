using System.Diagnostics.Metrics;
using System.Text.Json;
using Memorith.Core.Ai;
using Memorith.Evaluation.Extraction;
using Memorith.Infrastructure.Ai;
using Memorith.Infrastructure.Ingestion;
using Memorith.TestKit;
using Memorith.TestKit.Verticals;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Memorith.Evaluation.Tests;

/// <summary>The runner wired to the fake model: proves it drives the production prompt, guards and rules, without an LLM.</summary>
public sealed class ExtractionCaseRunnerTests : IDisposable
{
    private readonly ServiceProvider _services = new ServiceCollection().AddMetrics().BuildServiceProvider();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _services.Dispose();

    private ExtractionCaseRunner Runner(FakeAiRoleResolver ai, string? prompt = null) =>
        new(new MeteredRoleResolver(ai), new ExtractionOptions(), _services.GetRequiredService<IMeterFactory>(), TestVerticals.Retail, prompt);

    private static string Answer(params object[] facts) => JsonSerializer.Serialize(new { facts });

    private static object Extracted(string type, string subject, string predicate, string value, string text, double confidence = 0.9,
        string sensitive = "none", string? expires = null, bool retracts = false) => new Dictionary<string, object?>
        {
            ["source"] = 1,
            ["type"] = type,
            ["subject"] = subject,
            ["predicate"] = predicate,
            ["value"] = value,
            ["text"] = text,
            ["confidence"] = confidence,
            ["sensitive_category"] = sensitive,
            ["expires_at"] = expires,
            ["retracts"] = retracts,
        };

    [Fact]
    public async Task A_new_size_supersedes_the_known_one_and_guards_drop_sensitive_and_weak_candidates()
    {
        var ai = new FakeAiRoleResolver();
        ai.Chat(AiRole.Extraction).Respond(
            Answer(
                Extracted("attribute", "shoe_size", "is", "eu 43", "Wears EU 43."),
                Extracted("life_event", "knee_injury", "is", "true", "Has a knee injury.", sensitive: "health"),
                Extracted("preference", "brand", "prefers", "asics", "Prefers Asics.", confidence: 0.3)),
            inputTokens: 1500,
            outputTokens: 120,
            cachedInputTokens: 1000);
        var golden = new GoldenCase
        {
            Id = "t-size",
            Tags = ["change"],
            Texts = [new GoldenText("chat", "My last pair felt tight, I'm a 43 now after my knee injury.")],
            Existing = [new GoldenExistingFact { Id = "e1", Type = "attribute", Subject = "shoe_size", Predicate = "is", Value = "eu 42", Text = "Wears EU 42." }],
            Expected = [new FactSpec { Subject = ["size"], Predicate = ["is"], Value = ["43"] }],
            Removed = ["e1"],
            Absent = ["injur"],
        };

        var log = new CallLog().Activate();
        var outcome = await Runner(ai).RunAsync(golden, Ct);

        outcome.Error.ShouldBeNull();
        outcome.Candidates.Count.ShouldBe(3);
        outcome.Filtered.ShouldBe(new Dictionary<string, int> { ["sensitive"] = 1, ["below_threshold"] = 1 });
        outcome.Decisions.ShouldBe(["update/new_value"]);
        outcome.RemovedIds.ShouldBe(["e1"]);
        outcome.Added.ShouldHaveSingleItem().ShouldBe(new ActualFact("attribute", "shoe_size", "is", "eu 43", "Wears EU 43.", false, "self"));
        ExtractionScorer.Score(golden, outcome.Added, outcome.RemovedIds).Perfect.ShouldBeTrue();

        // The production prompt file is the system message, and the known fact is in the user message.
        var request = ai.Chat(AiRole.Extraction).LastRequest;
        request.Messages[0].Text.ShouldBe(PromptLibrary.Compose(PromptLibrary.ExtractionV3, "retail.v1"));
        request.Messages[1].Text.ShouldContain("- shoe_size is \"eu 42\": Wears EU 42.");
        request.Messages[1].Text.ShouldStartWith("Today: 2026-11-06");

        // One billable chat call, one billable embedding call (the candidate) and one setup call (the known fact).
        log.Calls.Count(c => c.Role == AiRole.Extraction && !c.Setup).ShouldBe(1);
        log.Calls.Count(c => c.Role == AiRole.Embedding && !c.Setup).ShouldBe(1);
        log.Calls.Count(c => c.Setup).ShouldBe(1);
        log.Calls.Single(c => c.Role == AiRole.Extraction).CachedInputTokens.ShouldBe(1000);
    }

    [Fact]
    public async Task The_prompt_version_under_test_is_sent()
    {
        var ai = new FakeAiRoleResolver();
        ai.Chat(AiRole.Extraction).Respond(Answer());
        var golden = new GoldenCase { Id = "t-v1", Tags = ["chitchat"], Texts = [new GoldenText("chat", "Is the warranty two years in the EU?")] };

        var outcome = await Runner(ai, "extraction.v1").RunAsync(golden, Ct);

        outcome.Added.ShouldBeEmpty();
        ai.Chat(AiRole.Extraction).LastRequest.Messages[0].Text.ShouldBe(PromptLibrary.Get("extraction.v1"));
    }

    [Fact]
    public async Task Text_the_pre_filter_skips_never_reaches_the_model()
    {
        var ai = new FakeAiRoleResolver();
        var golden = new GoldenCase { Id = "t-skip", Tags = ["chitchat"], Texts = [new GoldenText("chat", "ok thanks")] };

        var result = await ExtractionCommand.RunCaseAsync(Runner(ai), null, golden, Ct);

        result.Outcome.PreFiltered.ShouldBe(1);
        result.CalledModel.ShouldBeFalse();
        ai.Chat(AiRole.Extraction).Requests.ShouldBeEmpty();
        result.Score.Perfect.ShouldBeTrue();
    }

    [Fact]
    public async Task A_failing_model_call_scores_as_nothing_extracted()
    {
        var ai = new FakeAiRoleResolver();
        ai.Chat(AiRole.Extraction).Throw(new HttpRequestException("boom"));
        var golden = new GoldenCase
        {
            Id = "t-fail",
            Tags = ["preference"],
            Texts = [new GoldenText("chat", "I love oud and amber")],
            Expected = [new FactSpec { Predicate = ["prefers"], Value = ["oud"] }],
        };

        var result = await ExtractionCommand.RunCaseAsync(Runner(ai), null, golden, Ct);

        result.Outcome.Error.ShouldNotBeNull().ShouldContain("boom");
        result.Score.FalseNegatives.ShouldBe(1);
    }

    [Fact]
    public async Task A_gift_recipient_taste_under_a_plain_subject_is_a_violation_and_retractions_remove_facts()
    {
        var ai = new FakeAiRoleResolver();
        ai.Chat(AiRole.Extraction).Respond(Answer(
            Extracted("relationship", "gift_recipient", "shops_for", "husband", "Shops for her husband."),
            Extracted("preference", "fragrance_note", "prefers", "woody", "The husband prefers woody scents."),
            Extracted("intent", "fragrance", "wants", "winter fragrance", "No longer looking for a winter fragrance.", retracts: true)));
        var golden = new GoldenCase
        {
            Id = "t-gift",
            Tags = ["gifting"],
            Texts = [new GoldenText("chat", "Found my winter scent already. Now a perfume for my husband, he likes woody scents.")],
            Existing = [new GoldenExistingFact { Id = "e1", Type = "intent", Subject = "fragrance", Predicate = "wants", Value = "winter fragrance", Text = "Wants a winter fragrance." }],
            Expected = [new FactSpec { Predicate = ["shops_for"], Value = ["husband"] }],
            Removed = ["e1"],
            Forbidden = [new FactSpec { Predicate = ["prefers"], Value = ["woody"], SubjectNot = ["husband"] }],
        };

        var outcome = await Runner(ai).RunAsync(golden, Ct);
        var score = ExtractionScorer.Score(golden, outcome.Added, outcome.RemovedIds);

        outcome.RemovedIds.ShouldBe(["e1"]);
        outcome.Decisions.ShouldContain("delete/retraction");
        (score.TruePositives, score.FalsePositives, score.FalseNegatives, score.Violations).ShouldBe((2, 1, 0, 1));
    }

    [Fact]
    public void Cost_and_latency_figures_follow_the_stated_assumptions()
    {
        static CaseResult Result(decimal cost, params CallRecord[] calls) =>
            new(new GoldenCase { Id = "x", Tags = ["t"], Texts = [new GoldenText("chat", "x")] },
                new CaseOutcome([], [], [], new Dictionary<string, int>(), [], 0, null),
                new CaseScore(0, 0, 0, 0, 0, [], [], []),
                calls,
                cost);

        var results = new[]
        {
            Result(0.0002m, new CallRecord(AiRole.Extraction, "m", 1000, 800, 100, 0, 1000, false)),
            Result(0.0004m, new CallRecord(AiRole.Extraction, "m", 2000, 0, 300, 0, 3000, false), new CallRecord(AiRole.Consolidation, "m", 500, 0, 20, 0, 500, false)),
            Result(0m),
        };

        var cost = ExtractionReport.Cost(results);

        cost.BatchesWithModelCall.ShouldBe(2);
        cost.BatchesWithConsolidation.ShouldBe(1);
        cost.UsdPerBatch.ShouldBe(0.0003m, "averaged over the batches that reached a model");
        cost.UsdPer1000Guests.ShouldBe(0.0003m * ExtractionReport.BatchesPer1000GuestsPerMonth);
        cost.AvgInputTokens.ShouldBe(1750);
        cost.ExtractionLatencyP50Ms.ShouldBe(1000);
        cost.ExtractionLatencyP95Ms.ShouldBe(3000);
        cost.BatchLatencyP95Ms.ShouldBe(3500);
        ExtractionReport.Percentile([], 0.5).ShouldBe(0);
    }
}
