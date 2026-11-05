using System.Text;
using Memorith.Core.Catalog;
using Microsoft.Extensions.Configuration;
using Shouldly;

namespace Memorith.Connectors.Catalog.Json.Tests;

public class EmbeddingFieldsBindingTests
{
    private static CatalogOptions Bind(string json) =>
        JsonCatalogServiceCollectionExtensions.BindCatalogOptions(
            new ConfigurationBuilder()
                .AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json)))
                .Build()
                .GetSection(CatalogOptions.SectionName));

    [Fact]
    public void Catalog_Embedding_Fields_replaces_the_defaults()
    {
        var options = Bind("""{ "Catalog": { "Embedding": { "Fields": [ "name", "olfactoryFamily", "description" ] } } }""");

        options.Embedding.EffectiveFields.ShouldBe(["name", "olfactoryFamily", "description"]);
    }

    [Fact]
    public void Without_Catalog_Embedding_the_defaults_apply()
    {
        Bind("""{ "Catalog": { "Source": "json" } }""").Embedding.EffectiveFields
            .ShouldBe(["name", "brand", "categories", "description"]);
    }
}
