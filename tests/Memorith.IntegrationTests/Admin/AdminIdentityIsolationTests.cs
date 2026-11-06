using System.Reflection;
using Memorith.Admin.Identity;
using NetArchTest.Rules;
using Shouldly;

namespace Memorith.IntegrationTests.Admin;

/// <summary>
/// Architecture rule (CLAUDE.md, ADR-0013): the admin identity store lives only in Memorith.Admin; the API, the workers
/// and the shared infrastructure they run on must not reference it.
/// </summary>
public class AdminIdentityIsolationTests
{
    private static readonly string[] ForbiddenDependencies =
    [
        "Memorith.Admin",
        "Microsoft.AspNetCore.Identity",
    ];

    [Theory]
    [InlineData("Memorith.Api")]
    [InlineData("Memorith.Workers")]
    [InlineData("Memorith.Infrastructure")]
    [InlineData("Memorith.Core")]
    public void Assembly_does_not_reference_the_admin_identity_store(string assemblyName)
    {
        var assembly = Assembly.Load(new AssemblyName(assemblyName));

        var referenced = assembly.GetReferencedAssemblies().Select(a => a.Name ?? string.Empty).ToList();
        referenced.ShouldNotContain(name => ForbiddenDependencies.Any(f =>
            name.Equals(f, StringComparison.OrdinalIgnoreCase) || name.StartsWith(f + ".", StringComparison.OrdinalIgnoreCase)));

        var result = Types.InAssembly(assembly).ShouldNot().HaveDependencyOnAny(ForbiddenDependencies).GetResult();
        result.IsSuccessful.ShouldBeTrue($"Offending types: {string.Join(", ", result.FailingTypeNames ?? [])}");
    }

    [Fact]
    public void Admin_identity_context_lives_in_the_admin_assembly_and_its_own_schema()
    {
        typeof(AdminIdentityDbContext).Assembly.GetName().Name.ShouldBe("Memorith.Admin");
        AdminIdentityDbContext.Schema.ShouldBe("admin_identity");
    }
}
