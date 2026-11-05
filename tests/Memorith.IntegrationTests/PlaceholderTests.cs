using Memorith.Core;
using Shouldly;

namespace Memorith.IntegrationTests;

// Placeholder until the Testcontainers fixture (pgvector/pgvector:pg17) lands with T0.4.
public class PlaceholderTests
{
    [Fact]
    public void Test_project_loads_the_domain_assembly()
    {
        CoreAssembly.Assembly.GetName().Name.ShouldBe("Memorith.Core");
    }
}
