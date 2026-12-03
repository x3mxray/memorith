using System.Text.Json;
using Shouldly;

namespace Memorith.Connectors.Sitecore.ExperienceEdge.Tests;

public class EdgeItemNormalizerTests
{
    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static string Normalize(string item, ExperienceEdgeOptions? options = null, ExperienceEdgeQuery? query = null)
    {
        var normalizer = new EdgeItemNormalizer(options ?? new ExperienceEdgeOptions(), query ?? new ExperienceEdgeQuery { Kind = "k" });
        return normalizer.Normalize(Parse(item)).Record.ToJsonString();
    }

    [Fact]
    public void Item_metadata_is_renamed_and_the_url_becomes_its_path()
    {
        Normalize("""{ "id": "11111111AAAA4BBB8CCC000000000001", "name": "Bali", "path": "/a/Bali", "url": { "path": "/Destinations/Bali", "url": "https://x/Destinations/Bali" } }""")
            .ShouldBe("""{"itemName":"Bali","itemPath":"/a/Bali","url":"/Destinations/Bali","id":"11111111-aaaa-4bbb-8ccc-000000000001"}""");
    }

    [Theory]
    [InlineData("D", "11111111-aaaa-4bbb-8ccc-000000000001")]
    [InlineData("N", "11111111aaaa4bbb8ccc000000000001")]
    public void Guid_ids_are_written_in_the_configured_format(string format, string expected)
    {
        var normalizer = new EdgeItemNormalizer(new ExperienceEdgeOptions { IdFormat = format }, new ExperienceEdgeQuery());

        normalizer.NormalizeId("{11111111-AAAA-4BBB-8CCC-000000000001}").ShouldBe(expected);
        normalizer.NormalizeId(" 11111111AAAA4BBB8CCC000000000001 ").ShouldBe(expected);
        normalizer.NormalizeId(" not-a-guid ").ShouldBe("not-a-guid");
    }

    [Fact]
    public void Field_values_are_unwrapped_and_names_camel_cased()
    {
        const string item = """
            { "id": "x", "fields": [
              { "name": "Title", "jsonValue": { "value": "Bali" } },
              { "name": "Short Description", "jsonValue": { "value": "Island" } },
              { "name": "DirectFromDXB", "jsonValue": { "value": true } },
              { "name": "Image", "jsonValue": { "value": { "src": "/bali.jpg", "alt": "Bali" } } },
              { "name": "Booking", "jsonValue": { "value": { "href": "/book", "text": "Book" } } },
              { "name": "Empty", "jsonValue": null }
            ] }
            """;

        Normalize(item).ShouldBe(
            """{"title":"Bali","shortDescription":"Island","directFromDXB":true,"image":{"src":"/bali.jpg","alt":"Bali"},"booking":{"href":"/book","text":"Book"},"empty":null,"id":"x"}""");
    }

    [Fact]
    public void Field_names_are_kept_when_camel_case_is_off()
    {
        Normalize("""{ "fields": [ { "name": "DirectFromDXB", "jsonValue": { "value": true } } ] }""", new ExperienceEdgeOptions { CamelCaseFieldNames = false })
            .ShouldBe("""{"DirectFromDXB":true}""");
    }

    [Fact]
    public void Linked_items_become_their_label_field_or_display_name()
    {
        const string item = """
            { "fields": [
              { "name": "Label", "jsonValue": { "id": "a", "name": "beach", "displayName": "Beach label", "fields": { "Title": { "value": "Beach" } } } },
              { "name": "Seasons", "jsonValue": [ { "id": "b", "name": "spring", "displayName": "Spring" }, { "id": "c", "name": "summer" } ] }
            ] }
            """;

        Normalize(item).ShouldBe("""{"label":"Beach label","seasons":["Spring","summer"]}""", "without a label field: display name, then name");
        Normalize(item, query: new ExperienceEdgeQuery { LinkLabelField = "title" })
            .ShouldBe("""{"label":"Beach","seasons":["Spring","summer"]}""", "the label field (ignoring case) where the linked item has it");
    }

    [Fact]
    public void A_field_named_id_does_not_replace_the_item_id_but_others_override_metadata()
    {
        Normalize("""{ "id": "item", "name": "n", "fields": [ { "name": "Id", "jsonValue": { "value": "field" } }, { "name": "ItemName", "jsonValue": { "value": "from field" } } ] }""")
            .ShouldBe("""{"itemName":"from field","id":"item"}""");
    }

    [Fact]
    public void Link_fields_report_their_linked_ids()
    {
        var query = new ExperienceEdgeQuery { Kind = "destination" };
        query.Links.Add(new ExperienceEdgeLink { Field = "hotels", Attribute = "destinationId" });
        var normalizer = new EdgeItemNormalizer(new ExperienceEdgeOptions(), query);

        var (_, links) = normalizer.Normalize(Parse("""
            { "id": "d", "fields": [
              { "name": "Hotels", "jsonValue": [ { "id": "22222222-AAAA-4BBB-8CCC-000000000001", "name": "h1" }, { "id": "22222222AAAA4BBB8CCC000000000002", "name": "h2" } ] },
              { "name": "Activities", "jsonValue": [ { "id": "33333333-aaaa-4bbb-8ccc-000000000001", "name": "surfing" } ] }
            ] }
            """));

        links.Keys.ShouldBe(["Hotels"]);
        links["Hotels"].ShouldBe(["22222222-aaaa-4bbb-8ccc-000000000001", "22222222-aaaa-4bbb-8ccc-000000000002"]);
    }
}
