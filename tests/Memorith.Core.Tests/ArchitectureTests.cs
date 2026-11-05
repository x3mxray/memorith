using NetArchTest.Rules;
using Shouldly;

namespace Memorith.Core.Tests;

public class ArchitectureTests
{
    // Core is the domain: no infrastructure, persistence or AI provider dependencies.
    private static readonly string[] ForbiddenDependencies =
    [
        "Memorith.Infrastructure",
        "Microsoft.EntityFrameworkCore",
        "OpenAI",
        "Npgsql",
        "Wolverine",
        "JasperFx",
    ];

    // The recommendation engine is pure logic shared by the API, the workers and the admin panel: on top of Core's
    // rules, no ASP.NET, no pgvector, no configuration binding, and no LLM access (the rerank hook is an interface;
    // its implementation lives in the infrastructure layer).
    private static readonly string[] ForbiddenRecommendationDependencies =
    [
        .. ForbiddenDependencies,
        "Pgvector",
        "Microsoft.AspNetCore",
        "Microsoft.Extensions.AI",
        "Microsoft.Extensions.Configuration",
        "Microsoft.Extensions.Caching",
    ];

    [Fact]
    public void Recommendation_types_do_not_depend_on_infrastructure_hosting_or_ai()
    {
        var result = Types.InAssembly(Memorith.Core.Recommendations.RecommendationsAssembly.Assembly)
            .ShouldNot()
            .HaveDependencyOnAny(ForbiddenRecommendationDependencies)
            .GetResult();

        result.IsSuccessful.ShouldBeTrue(
            $"Offending types: {string.Join(", ", result.FailingTypeNames ?? [])}");
    }

    [Fact]
    public void Recommendation_assembly_references_only_core_and_the_framework()
    {
        var referenced = Memorith.Core.Recommendations.RecommendationsAssembly.Assembly.GetReferencedAssemblies()
            .Select(a => a.Name ?? string.Empty)
            .Where(name => !name.StartsWith("System", StringComparison.Ordinal) && name != "netstandard" && name != "mscorlib")
            .ToList();

        referenced.ShouldBe(["Memorith.Core"]);
    }

    [Fact]
    public void Core_types_do_not_depend_on_infrastructure_ef_core_or_provider_sdks()
    {
        var result = Types.InAssembly(CoreAssembly.Assembly)
            .ShouldNot()
            .HaveDependencyOnAny(ForbiddenDependencies)
            .GetResult();

        result.IsSuccessful.ShouldBeTrue(
            $"Offending types: {string.Join(", ", result.FailingTypeNames ?? [])}");
    }

    [Fact]
    public void Message_contracts_are_immutable_sealed_records_with_a_tenant()
    {
        var contracts = CoreAssembly.Assembly.GetTypes()
            .Where(t => t.Namespace == "Memorith.Core.Messages" && t.IsClass && !t.IsAbstract && !t.IsNested)
            .ToList();

        contracts.ShouldNotBeEmpty();
        foreach (var type in contracts)
        {
            type.IsSealed.ShouldBeTrue($"{type.Name} must be sealed");
            type.GetMethod("<Clone>$").ShouldNotBeNull($"{type.Name} must be a record");
            typeof(Messages.IMemorithMessage).IsAssignableFrom(type).ShouldBeTrue($"{type.Name} must carry a tenant id");
            type.GetProperties().Where(p => p.SetMethod is { } setter && !setter.ReturnParameter
                    .GetRequiredCustomModifiers().Contains(typeof(System.Runtime.CompilerServices.IsExternalInit)))
                .ShouldBeEmpty($"{type.Name} must have init-only properties");
        }
    }

    [Fact]
    public void Core_assembly_does_not_reference_infrastructure_ef_core_or_provider_sdks()
    {
        var referenced = CoreAssembly.Assembly.GetReferencedAssemblies()
            .Select(a => a.Name ?? string.Empty)
            .ToList();

        var offending = referenced
            .Where(name => ForbiddenDependencies.Any(f =>
                name.Equals(f, StringComparison.OrdinalIgnoreCase)
                || name.StartsWith(f + ".", StringComparison.OrdinalIgnoreCase)))
            .ToList();

        offending.ShouldBeEmpty();
    }
}
