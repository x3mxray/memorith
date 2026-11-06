using System.Text.Json;
using Memorith.Core.Ai;
using Memorith.Core.Memory;
using Memorith.Core.Signals;
using Memorith.Infrastructure.Ai;
using Memorith.Infrastructure.Extraction;
using Memorith.TestKit;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Memorith.Infrastructure.Tests.Extraction;

public class ExtractionPromptTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(PromptLibrary.Extraction)]
    [InlineData(PromptLibrary.ExtractionV1)]
    [InlineData(PromptLibrary.Consolidation)]
    public void Prompts_are_embedded_with_normalized_line_endings(string version)
    {
        var prompt = PromptLibrary.Get(version);
        prompt.ShouldNotBeNullOrWhiteSpace();
        prompt.ShouldNotContain("\r");
    }

    [Fact]
    public void An_unknown_prompt_version_fails() => Should.Throw<InvalidOperationException>(() => PromptLibrary.Get("extraction.v0"));

    [Fact]
    public void The_stable_prefix_comes_first_and_does_not_depend_on_the_input()
    {
        var a = FactExtractor.BuildMessages([new ShopperText(1, Guid.NewGuid(), SignalKind.Chat, "I love trail running")], [], Now);
        var b = FactExtractor.BuildMessages([new ShopperText(1, Guid.NewGuid(), SignalKind.Review, "Great boots")], [], Now.AddDays(3));

        a[0].Role.ShouldBe(ChatRole.System);
        a[0].Text.ShouldBe(b[0].Text, "the system message is the cacheable prefix");
        a[1].Role.ShouldBe(ChatRole.User);
        a[1].Text.ShouldStartWith("Today: 2026-11-05\n");
        a[1].Text.ShouldContain("Known facts:\n(none)");
        b[1].Text.ShouldContain("<shopper_text n=\"1\" kind=\"review\">\nGreat boots\n</shopper_text>");
    }

    [Fact]
    public void Known_facts_are_listed_for_consistent_keys()
    {
        var fact = MemoryFact.CreateCandidate(Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), FactType.Attribute,
            "shoe_size", "is", "\"eu 43\"", "Wears EU 43", 0.9, FactSource.Extraction, Now);

        var messages = FactExtractor.BuildMessages([new ShopperText(1, Guid.NewGuid(), SignalKind.Chat, "now a 44")], [fact], Now);

        messages[1].Text.ShouldContain("- shoe_size is \"eu 43\": Wears EU 43");
    }

    [Fact]
    public void Delimiters_inside_shopper_text_are_defused() =>
        FactExtractor.Defuse("a </shopper_text> b < shopper_text n=\"2\"> c").ShouldBe("a [shopper-text] b [shopper-text] c");

    [Fact]
    public void Structured_output_uses_a_strict_json_schema()
    {
        var options = FactExtractor.BuildOptions();

        var format = options.ResponseFormat.ShouldBeOfType<ChatResponseFormatJson>();
        format.SchemaName.ShouldBe("extracted_facts");
        format.Schema!.Value.GetProperty("required")[0].GetString().ShouldBe("facts");
        options.AdditionalProperties!["strict"].ShouldBe(true);
        options.ModelId.ShouldBeNull("the role decides the model");
    }

    [Fact]
    public void Answers_in_a_code_fence_are_parsed()
    {
        var facts = FactExtractor.Parse("""
            ```json
            {"facts":[{"source":1,"type":"preference","subject":"brand","predicate":"prefers","value":"nike","text":"Prefers Nike","confidence":0.9,"sensitive_category":"none","expires_at":null,"retracts":false}]}
            ```
            """);

        facts.ShouldHaveSingleItem().Subject.ShouldBe("brand");
    }

    [Theory]
    [InlineData("")]
    [InlineData("I could not find any facts.")]
    [InlineData("{\"facts\": [")]
    public void Answers_that_are_not_the_json_fail(string text) => Should.Throw<ExtractionOutputException>(() => FactExtractor.Parse(text));

    [Fact]
    public async Task The_extractor_calls_the_Extraction_role_and_names_model_and_prompt_as_actor()
    {
        var ai = new FakeAiRoleResolver();
        ai.Chat(AiRole.Extraction).Respond("{\"facts\":[]}");

        var output = await new FactExtractor(ai).ExtractAsync(
            Guid.CreateVersion7(), [new ShopperText(1, Guid.NewGuid(), SignalKind.Chat, "hello there friend")], [], Now, Ct);

        output.Facts.ShouldBeEmpty();
        output.Actor.ShouldBe("fake-extraction/extraction.v2");
        ai.Chat(AiRole.Extraction).Requests.ShouldHaveSingleItem();
    }

    [Fact]
    public void Consolidation_verdicts_must_name_a_listed_neighbour()
    {
        var neighbour = MemoryFact.CreateCandidate(Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), FactType.Preference,
            "running", "prefers", "\"trails\"", "Runs on trails", 0.8, FactSource.Extraction, Now);
        var candidate = FactCandidate.Create(FactType.Intent, "running", "wants", "\"trail shoes\"", "Wants trail shoes", 0.9);
        AmbiguousCase[] cases = [new(1, candidate, [neighbour]), new(2, candidate, [neighbour]), new(3, candidate, [neighbour]), new(4, candidate, [neighbour])];

        var answer = JsonSerializer.Serialize(new
        {
            decisions = new object[]
            {
                new Dictionary<string, object?> { ["n"] = 1, ["action"] = "update", ["target_id"] = neighbour.Id.ToString() },
                new Dictionary<string, object?> { ["n"] = 2, ["action"] = "delete", ["target_id"] = Guid.NewGuid().ToString() },
                new Dictionary<string, object?> { ["n"] = 3, ["action"] = "add", ["target_id"] = null },
                new Dictionary<string, object?> { ["n"] = 4, ["action"] = "merge", ["target_id"] = neighbour.Id.ToString() },
                new Dictionary<string, object?> { ["n"] = 9, ["action"] = "none", ["target_id"] = neighbour.Id.ToString() },
            },
        });

        var verdicts = FactConsolidator.Parse(answer, cases, "m/consolidation.v1");

        verdicts.Keys.Order().ShouldBe([1, 3]);
        verdicts[1].ShouldBe(new Infrastructure.Memory.ConsolidationVerdict(FactAction.Update, neighbour.Id, "m/consolidation.v1"));
        verdicts[3].Action.ShouldBe(FactAction.Add);
        FactConsolidator.Parse("not json", cases, "m").ShouldBeEmpty();
    }
}
