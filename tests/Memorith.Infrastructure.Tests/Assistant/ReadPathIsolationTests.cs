using Memorith.Infrastructure.Recommendations;
using NetArchTest.Rules;
using Shouldly;

namespace Memorith.Infrastructure.Tests.Assistant;

/// <summary>
/// The recommendations read path stays LLM-free and separate from the conversation path (CLAUDE.md rules, ADR-0011,
/// ADR-0016): <see cref="RecommendationReader"/> depends on no chat client, no role resolver, no assistant code and no
/// Ask code (T4d.11).
/// </summary>
public class ReadPathIsolationTests
{
    private static readonly string[] ModelAccess =
    [
        "Microsoft.Extensions.AI.IChatClient",
        "Memorith.Core.Ai.IAiRoleResolver",
        "Memorith.Infrastructure.Assistant",
        "Memorith.Infrastructure.Ask",
    ];

    [Fact]
    public void RecommendationReader_has_no_IChatClient_or_assistant_dependency()
    {
        var result = Check(nameof(RecommendationReader));

        result.IsSuccessful.ShouldBeTrue($"Offending types: {string.Join(", ", result.FailingTypeNames ?? [])}");
    }

    [Fact]
    public void The_rule_catches_a_type_that_calls_a_model()
    {
        // Control: a name filter that matched nothing would make the rule above pass vacuously.
        var result = Check(nameof(Memorith.Infrastructure.Assistant.AssistantResponder));

        result.IsSuccessful.ShouldBeFalse();
    }

    [Fact]
    public void The_rule_catches_the_Ask_responder()
    {
        var result = Check(nameof(Memorith.Infrastructure.Ask.AskResponder));

        result.IsSuccessful.ShouldBeFalse();
    }

    private static NetArchTest.Rules.TestResult Check(string typeName) =>
        Types.InAssembly(typeof(RecommendationReader).Assembly)
            .That()
            .HaveName(typeName)
            .ShouldNot()
            .HaveDependencyOnAny(ModelAccess)
            .GetResult();

    [Fact]
    public void RecommendationReader_constructor_takes_no_model_access()
    {
        var parameters = typeof(RecommendationReader).GetConstructors().SelectMany(c => c.GetParameters()).Select(p => p.ParameterType.FullName ?? p.ParameterType.Name).ToList();

        parameters.ShouldNotBeEmpty();
        parameters.ShouldAllBe(t => !t.Contains("IChatClient") && !t.Contains("IAiRoleResolver") && !t.Contains(".Assistant.") && !t.Contains(".Ask."));
    }
}
