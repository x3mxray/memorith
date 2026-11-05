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
    ];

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
