using System.Text.Json;

namespace Memorith.Core.Catalog;

/// <summary>
/// A product feed. Streams raw records, each a JSON object in the source's own shape, plus one entry per
/// record the source could not read. A bad record never ends the stream; <see cref="CatalogFieldMapper"/>
/// turns the good ones into <see cref="ProductData"/>.
/// </summary>
public interface ICatalogSource
{
    /// <summary>Short source name stored on each product, e.g. <c>json</c>.</summary>
    string Name { get; }

    IAsyncEnumerable<CatalogRecord> ReadAsync(CancellationToken cancellationToken = default);
}

/// <summary>One raw record from an <see cref="ICatalogSource"/>, or the reason it could not be read.</summary>
public sealed record CatalogRecord
{
    private CatalogRecord(string location, JsonElement? value, string? error)
    {
        Location = location;
        Value = value;
        Error = error;
    }

    /// <summary>Where the record came from, for error reports, e.g. <c>products.json[12]</c> or <c>feed.jsonl:40</c>.</summary>
    public string Location { get; }

    /// <summary>The raw record; null when <see cref="Error"/> is set.</summary>
    public JsonElement? Value { get; }

    public string? Error { get; }

    /// <summary>
    /// The item kind the source knows for this record (for example from the query that returned it); used when the
    /// record has no kind field (<see cref="CatalogFieldMap.Kind"/>).
    /// </summary>
    public string? Kind { get; init; }

    public static CatalogRecord Read(string location, JsonElement value) => new(location, value, null);

    /// <summary>A record of a known item kind.</summary>
    public static CatalogRecord Read(string location, JsonElement value, string? kind) => new(location, value, null) { Kind = kind };

    public static CatalogRecord Failed(string location, string error)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(error);
        return new(location, null, error);
    }
}
