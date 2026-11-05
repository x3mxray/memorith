using Memorith.Infrastructure.Caching;
using Shouldly;

namespace Memorith.Infrastructure.Tests.Caching;

public class CacheKeysTests
{
    [Fact]
    public void Tenant_keys_start_with_the_tenant_id()
    {
        var tenant = Guid.Parse("6f1c2d3e-4b5a-4c7d-8e9f-0a1b2c3d4e5f");

        CacheKeys.ForTenant(tenant, "reco", "session", "s-1")
            .ShouldBe("t:6f1c2d3e-4b5a-4c7d-8e9f-0a1b2c3d4e5f:reco:session:s-1");
    }

    [Fact]
    public void Tenant_keys_need_a_tenant_and_a_part()
    {
        Should.Throw<ArgumentException>(() => CacheKeys.ForTenant(Guid.Empty, "reco"));
        Should.Throw<ArgumentException>(() => CacheKeys.ForTenant(Guid.NewGuid()));
    }

    [Fact]
    public void Global_keys_start_with_g()
    {
        CacheKeys.Global("catalog", "popular").ShouldBe("g:catalog:popular");
    }
}
