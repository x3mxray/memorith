using Memorith.Core.Catalog;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Memorith.Connectors.Sitecore.ExperienceEdge.Tests;

public class ExperienceEdgeOptionsTests
{
    private static ExperienceEdgeOptions Valid()
    {
        var options = new ExperienceEdgeOptions { ApiKey = "key" };
        options.Queries.Add(new ExperienceEdgeQuery { Kind = "destination", Root = "r", Template = "t" });
        return options;
    }

    [Fact]
    public void A_complete_section_is_valid()
    {
        Valid().Validate().ShouldBeEmpty();
    }

    [Fact]
    public void Exactly_one_credential_is_required()
    {
        var none = Valid();
        none.ApiKey = null;
        var both = Valid();
        both.ContextId = "ctx";

        none.Validate().ShouldContain(e => e.Contains("exactly one", StringComparison.Ordinal));
        both.Validate().ShouldContain(e => e.Contains("exactly one", StringComparison.Ordinal));
    }

    [Fact]
    public void Every_error_is_reported()
    {
        var options = new ExperienceEdgeOptions { ApiKey = "key", PageSize = 1001, IdFormat = "B", Endpoint = "not a url", Timeout = TimeSpan.Zero };
        options.Retry.MaxAttempts = 0;
        options.Queries.Add(new ExperienceEdgeQuery { Kind = "hotel", Root = "r" });
        options.Queries.Add(new ExperienceEdgeQuery { Kind = "Hotel", Query = "query { search { results { id } } }" });
        options.Queries.Add(new ExperienceEdgeQuery { Root = "r", Template = "t" });
        options.Queries[0].Links.Add(new ExperienceEdgeLink { Field = "Hotels" });

        var errors = options.Validate();

        errors.ShouldContain(e => e.Contains("PageSize", StringComparison.Ordinal));
        errors.ShouldContain(e => e.Contains("IdFormat", StringComparison.Ordinal));
        errors.ShouldContain(e => e.Contains("Endpoint", StringComparison.Ordinal));
        errors.ShouldContain(e => e.Contains("Timeout", StringComparison.Ordinal));
        errors.ShouldContain(e => e.Contains("Retry", StringComparison.Ordinal));
        errors.ShouldContain(e => e.Contains("Queries:0 needs Root and Template", StringComparison.Ordinal));
        errors.ShouldContain(e => e.Contains("Queries:2:Kind is required", StringComparison.Ordinal));
        errors.ShouldContain(e => e.Contains("Queries:0:Links", StringComparison.Ordinal));
        errors.ShouldContain(e => e.Contains("more than one query for kind 'hotel'", StringComparison.Ordinal));
    }

    [Fact]
    public void LinkedOnly_needs_another_query_with_links()
    {
        var alone = Valid();
        alone.Queries.Add(new ExperienceEdgeQuery { Kind = "hotel", Root = "r", Template = "t", LinkedOnly = true });
        var linked = Valid();
        linked.Queries[0].Links.Add(new ExperienceEdgeLink { Field = "Hotels", Attribute = "destinationId" });
        linked.Queries.Add(new ExperienceEdgeQuery { Kind = "hotel", Root = "r", Template = "t", LinkedOnly = true });

        alone.Validate().ShouldContain(e => e.Contains("Queries:1:LinkedOnly", StringComparison.Ordinal));
        linked.Validate().ShouldBeEmpty();
    }

    [Fact]
    public void No_queries_is_an_error()
    {
        new ExperienceEdgeOptions { ApiKey = "key" }.Validate().ShouldContain(e => e.Contains("Queries is empty", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null, null, ExperienceEdgeOptions.DeliveryEndpoint)]
    [InlineData(null, "ctx 1", ExperienceEdgeOptions.ContextEndpoint + "?sitecoreContextId=ctx%201")]
    [InlineData("https://edge.example/graphql?x=1", "ctx", "https://edge.example/graphql?x=1&sitecoreContextId=ctx")]
    [InlineData("https://edge.example/graphql", null, "https://edge.example/graphql")]
    public void The_endpoint_depends_on_the_credential(string? endpoint, string? contextId, string expected)
    {
        new ExperienceEdgeOptions { Endpoint = endpoint, ContextId = contextId }.ResolveEndpoint().AbsoluteUri.ShouldBe(expected);
    }

    [Fact]
    public void An_invalid_section_fails_when_the_source_is_resolved()
    {
        var section = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Catalog:Source"] = "edge", ["Catalog:FieldMap:Id"] = "id" })
            .Build()
            .GetSection(CatalogOptions.SectionName);
        using var services = new ServiceCollection().AddExperienceEdgeCatalogSource(section).BuildServiceProvider();

        var error = Should.Throw<ArgumentException>(() => services.GetRequiredService<ICatalogSource>());

        error.Message.ShouldContain("Catalog:Edge");
        error.Message.ShouldContain("ApiKey");
    }

    [Fact]
    public void The_travel_example_binds_its_queries_and_links()
    {
        var section = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "samples", "verticals", "travel", "catalog.edge.settings.json"))
            .Build()
            .GetSection(CatalogOptions.SectionName);

        var edge = section.GetSection("Edge").Get<ExperienceEdgeOptions>()!;

        section["Source"].ShouldBe(ExperienceEdgeCatalogSource.SourceName);
        edge.Queries.Select(q => q.Kind).ShouldBe(["destination", "hotel"]);
        var link = edge.Queries[0].Links.ShouldHaveSingleItem();
        link.Field.ShouldBe("Hotels");
        link.Attribute.ShouldBe("destinationId");
        edge.Queries[1].LinkedOnly.ShouldBeTrue("hotel options come only through a destination's Hotels");
        edge.ApiKey.ShouldBeNull("secrets never live in the example");
    }
}
