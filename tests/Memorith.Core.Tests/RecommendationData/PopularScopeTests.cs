using Memorith.Core.Behaviour;
using Memorith.Core.RecommendationData;
using Shouldly;

namespace Memorith.Core.Tests.RecommendationData;

public class PopularScopeTests
{
    [Fact]
    public void Category_scope_uses_the_category_affinity_key_normalization()
    {
        PopularScope.ForCategory("  Running Shoes ").ShouldBe("category:running shoes");
        PopularScope.ForCategory("Running Shoes")
            .ShouldBe(PopularScope.CategoryPrefix + BehaviourAggregate.NormalizeKey(AffinityDimension.Category, "running shoes"));
    }

    [Fact]
    public void Category_scope_is_cut_to_the_key_length_and_fits_the_column()
    {
        var scope = PopularScope.ForCategory(new string('x', 500));

        scope.Length.ShouldBe(PopularScope.CategoryPrefix.Length + BehaviourAggregate.MaxKeyLength);
        scope.Length.ShouldBeLessThanOrEqualTo(PopularScope.MaxLength);
    }
}
