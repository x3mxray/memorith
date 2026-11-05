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
