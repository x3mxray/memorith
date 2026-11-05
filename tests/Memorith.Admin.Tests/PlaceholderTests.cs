using Memorith.Admin.Components;
using Shouldly;

namespace Memorith.Admin.Tests;

// Placeholder until bUnit component tests and the dry-run guarantee tests are added.
public class PlaceholderTests
{
    [Fact]
    public void Admin_root_component_is_available()
    {
        typeof(App).Assembly.GetName().Name.ShouldBe("Memorith.Admin");
    }
}
