using System.Text.Json;
using Shouldly;

namespace Memorith.Connectors.Catalog.Json.Tests;

/// <summary>
/// Maps the real client feed, which is git-ignored and never committed. Runs only when
/// <c>MEMORITH_SAMPLE_CATALOG</c> points at the file (e.g. <c>data/examples/OrderCloud_products.json</c>);
/// skipped otherwise, including in CI.
/// </summary>
public class LocalClientFeedTests
{
    public const string Variable = "MEMORITH_SAMPLE_CATALOG";

    [Fact]
    public async Task The_client_feed_maps_with_zero_errors()
    {
        var file = Environment.GetEnvironmentVariable(Variable);
        Assert.SkipWhen(string.IsNullOrWhiteSpace(file) || !File.Exists(file), $"{Variable} is not set or the file does not exist.");

        var path = Path.GetFullPath(file!);
        var results = await FragranceCatalog.MapAllAsync(
            FragranceCatalog.Section(Path.GetDirectoryName(path)!, Path.GetFileName(path)));

        var failures = results.Where(r => !r.IsSuccess).Select(r => $"{r.Location}: {string.Join("; ", r.Errors)}").ToList();
        failures.ShouldBeEmpty();
        results.ShouldNotBeEmpty();
        TestContext.Current.TestOutputHelper?.WriteLine($"Mapped {results.Count} products from {Path.GetFileName(path)}.");

        var products = results.Select(r => r.Product!).ToList();
        products.Select(p => p.Sku).Distinct(StringComparer.Ordinal).Count().ShouldBe(products.Count);
        products.ShouldAllBe(p => p.ContentHash.Length == 64);
        foreach (var product in products)
        {
            var attributes = JsonDocument.Parse(product.Attributes).RootElement;
            foreach (var attribute in attributes.EnumerateObject())
            {
                (attribute.Value.ValueKind == JsonValueKind.String && attribute.Value.GetString()!.Length == 0).ShouldBeFalse();
                attribute.Name.ShouldNotBeOneOf("searchKeywords", "taxonomies", "language", "country", "sku", "price");
            }
        }
    }
}
