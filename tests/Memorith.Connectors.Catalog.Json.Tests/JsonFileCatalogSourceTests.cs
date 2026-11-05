using System.Text;
using Memorith.Core.Catalog;
using Shouldly;

namespace Memorith.Connectors.Catalog.Json.Tests;

public sealed class JsonFileCatalogSourceTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("memorith-catalog-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private void WriteFile(string name, string content, bool bom = false) =>
        File.WriteAllText(Path.Combine(_folder, name), content, new UTF8Encoding(bom));

    private async Task<List<CatalogRecord>> ReadAsync(string pattern = "*.json", bool recursive = false)
    {
        var source = new JsonFileCatalogSource(new JsonCatalogSourceOptions { Path = _folder, Pattern = pattern, Recursive = recursive });
        var records = new List<CatalogRecord>();
        await foreach (var record in source.ReadAsync(TestContext.Current.CancellationToken))
        {
            records.Add(record);
        }

        return records;
    }

    [Fact]
    public async Task Reads_a_json_array_file()
    {
        WriteFile("a.json", """[ {"sku": "1"}, {"sku": "2"} ]""", bom: true);

        var records = await ReadAsync();

        records.Select(r => r.Location).ShouldBe(["a.json[0]", "a.json[1]"]);
        records.ShouldAllBe(r => r.Error == null);
        records[1].Value!.Value.GetProperty("sku").GetString().ShouldBe("2");
    }

    [Fact]
    public async Task Reads_json_lines_by_extension_or_content_and_reports_bad_lines()
    {
        WriteFile("a.jsonl", "{\"sku\": \"1\"}\n\nnot json\n[1]\n{\"sku\": \"2\"}\n");
        WriteFile("b.json", "{\"sku\": \"3\"}\r\n{\"sku\": \"4\"}\r\n");

        var records = await ReadAsync("*.json;*.jsonl");

        records.Select(r => r.Location).ShouldBe(["a.jsonl:1", "a.jsonl:3", "a.jsonl:4", "a.jsonl:5", "b.json:1", "b.json:2"]);
        records[1].Error.ShouldNotBeNull().ShouldStartWith("invalid JSON");
        records[2].Error.ShouldNotBeNull().ShouldContain("not an object");
        records.Count(r => r.Error == null).ShouldBe(4);
    }

    [Fact]
    public async Task A_non_object_array_item_is_reported_and_the_rest_of_the_array_is_read()
    {
        WriteFile("a.json", """[ {"sku": "1"}, "oops", null, {"sku": "2"} ]""");

        var records = await ReadAsync();

        records.Select(r => r.Error == null).ShouldBe([true, false, false, true]);
    }

    [Fact]
    public async Task A_syntax_error_ends_that_file_but_not_the_batch()
    {
        WriteFile("a.json", """[ {"sku": "1"}, {"sku": "2", ]""");
        WriteFile("b.json", """[ {"sku": "3"} ]""");
        WriteFile("c.json", "\"just a string\"");
        WriteFile("d.json", "   ");

        var records = await ReadAsync();

        records.Select(r => (r.Location, r.Error == null)).ShouldBe(
            [("a.json[0]", true), ("a.json[1]", false), ("b.json[0]", true), ("c.json", false)]);
        records[1].Error.ShouldNotBeNull().ShouldContain("rest of the file is skipped");
    }

    [Fact]
    public async Task Streams_a_large_array_one_record_at_a_time()
    {
        var builder = new StringBuilder("[");
        for (var i = 0; i < 20_000; i++)
        {
            builder.Append(i == 0 ? string.Empty : ",").Append("{\"sku\":\"S-").Append(i).Append("\",\"name\":\"Product ").Append(i).Append("\"}");
        }

        WriteFile("big.json", builder.Append(']').ToString());

        var count = 0;
        var source = new JsonFileCatalogSource(new JsonCatalogSourceOptions { Path = _folder });
        await foreach (var record in source.ReadAsync(TestContext.Current.CancellationToken))
        {
            record.Error.ShouldBeNull();
            count++;
        }

        count.ShouldBe(20_000);
    }

    [Fact]
    public async Task A_record_larger_than_the_read_buffer_is_read_whole()
    {
        var description = new string('x', 300_000);
        WriteFile("a.json", $$"""[ {"sku": "1", "description": "{{description}}"}, {"sku": "2"} ]""");

        var records = await ReadAsync();

        records.Count.ShouldBe(2);
        records[0].Value!.Value.GetProperty("description").GetString()!.Length.ShouldBe(300_000);
        records[1].Value!.Value.GetProperty("sku").GetString().ShouldBe("2");
    }

    [Fact]
    public async Task Files_are_read_in_name_order_and_subfolders_only_when_recursive()
    {
        WriteFile("b.json", """[ {"sku": "b"} ]""");
        WriteFile("a.json", """[ {"sku": "a"} ]""");
        Directory.CreateDirectory(Path.Combine(_folder, "sub"));
        WriteFile(Path.Combine("sub", "c.json"), """[ {"sku": "c"} ]""");
        WriteFile("ignored.txt", """[ {"sku": "x"} ]""");

        (await ReadAsync()).Select(r => r.Location).ShouldBe(["a.json[0]", "b.json[0]"]);
        (await ReadAsync(recursive: true)).Select(r => r.Location).ShouldBe(["a.json[0]", "b.json[0]", "sub/c.json[0]"]);
    }

    [Fact]
    public async Task A_missing_folder_fails_the_sync()
    {
        var source = new JsonFileCatalogSource(new JsonCatalogSourceOptions { Path = Path.Combine(_folder, "missing") });

        await Should.ThrowAsync<DirectoryNotFoundException>(async () =>
        {
            await foreach (var unused in source.ReadAsync(TestContext.Current.CancellationToken))
            {
            }
        });
    }

    [Fact]
    public void A_path_is_required() =>
        Should.Throw<ArgumentException>(() => new JsonFileCatalogSource(new JsonCatalogSourceOptions()));
}
