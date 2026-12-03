using Memorith.Core.Memory;
using Shouldly;

namespace Memorith.Core.Tests.Memory;

public class SensitiveCategoriesTests
{
    [Theory]
    [InlineData("Was diagnosed with diabetes", SensitiveCategories.Health)]
    [InlineData("medical_condition", SensitiveCategories.Health)]
    [InlineData("Is pregnant", SensitiveCategories.Health)]
    [InlineData("Recovering from knee surgery", SensitiveCategories.Health)]
    [InlineData("Was in hospital last week", SensitiveCategories.Health)]
    [InlineData("Has a back injury", SensitiveCategories.Health)]
    [InlineData("Gets migraines from strong scents", SensitiveCategories.Health)]
    [InlineData("Wears a hearing aid", SensitiveCategories.Health)]
    [InlineData("Shops for maternity clothes", SensitiveCategories.Health)]
    [InlineData("Goes to church on Sundays", SensitiveCategories.Religion)]
    [InlineData("Is Muslim", SensitiveCategories.Religion)]
    [InlineData("diet is halal", SensitiveCategories.Religion)]
    [InlineData("Her husband keeps kosher", SensitiveCategories.Religion)]
    [InlineData("Wants halal-certified perfumes", SensitiveCategories.Religion)]
    [InlineData("Is fasting during Ramadan", SensitiveCategories.Religion)]
    [InlineData("Travelling for Eid", SensitiveCategories.Religion)]
    [InlineData("Needs a prayer room at the hotel", SensitiveCategories.Religion)]
    [InlineData("Plans the Hajj next year", SensitiveCategories.Religion)]
    [InlineData("ethnicity", SensitiveCategories.Ethnicity)]
    [InlineData("Is gay", SensitiveCategories.SexualOrientation)]
    [InlineData("Voted for the Greens", SensitiveCategories.PoliticalViews)]
    [InlineData("political_views", SensitiveCategories.PoliticalViews)]
    [InlineData("home_address", SensitiveCategories.PreciseLocation)]
    [InlineData("Lives at 12 Baker Street", SensitiveCategories.PreciseLocation)]
    public void Sensitive_statements_are_detected(string text, string category) =>
        SensitiveCategories.Detect(text).ShouldBe(category);

    [Theory]
    [InlineData("Wears EU size 43")]
    [InlineData("Prefers Nike running shoes")]
    [InlineData("Training for a race")]
    [InlineData("Wants a GPS running watch")]
    [InlineData("Likes healthy snacks")]
    [InlineData("Buying a gift for daughter before 15 Dec")]
    [InlineData("Wants to visit temples in Kyoto")]
    [InlineData("Prefers fast check-in")]
    [InlineData("A friend lent her a guidebook")]
    [InlineData("Diet is vegetarian")]
    [InlineData("Prefers breakfast included")]
    public void Ordinary_shopping_facts_pass(string text) =>
        SensitiveCategories.Detect(text, "shoe_size", "is", """{"eu":43}""").ShouldBeNull();

    [Fact]
    public void Every_part_is_checked() =>
        SensitiveCategories.Detect("Likes tea", "religion", "is", "\"none\"").ShouldBe(SensitiveCategories.Religion);

    [Fact]
    public void The_api_actor_names_the_client_and_fits_the_column()
    {
        FactActors.Api("storefront-assistant").ShouldBe("api/storefront-assistant");
        FactActors.Api(new string('x', 300)).Length.ShouldBe(128);
    }
}
