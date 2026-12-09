using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Memorith.Core.Catalog;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Memorith.Connectors.Sitecore.ExperienceEdge;

/// <summary>
/// Reads catalog items from the Sitecore Experience Edge Delivery GraphQL API (<c>Catalog:Source = edge</c>, T4d.3).
/// <list type="bullet">
/// <item>One query per item kind (<see cref="ExperienceEdgeOptions.Queries"/>): every item under the kind's root whose
/// template (or base template) matches, read page by page with the search cursor. Each item becomes a raw record of that
/// kind (<see cref="CatalogRecord.Kind"/>), normalized by <see cref="EdgeItemNormalizer"/> so the kind's field map
/// applies as it would to a JSON feed.</item>
/// <item>Relations: a query's <see cref="ExperienceEdgeQuery.Links"/> write the linking item's id into each linked item
/// (a destination's <c>Hotels</c> → the hotel option's <c>destinationId</c>). Queries with links run first. A query with
/// <see cref="ExperienceEdgeQuery.LinkedOnly"/> skips the items no link reaches (an orphan hotel option).</item>
/// <item>Full sync only. A failed request (after retries) or GraphQL errors end the read with
/// <see cref="ExperienceEdgeException"/>, so the sync fails before any missing-product handling and nothing is deactivated
/// on a partial read. An item without an id is reported as a failed record by the mapper and skipped.</item>
/// </list>
/// </summary>
public sealed class ExperienceEdgeCatalogSource : ICatalogSource
{
    public const string SourceName = "edge";

    /// <summary>The generated query for a kind with <see cref="ExperienceEdgeQuery.Root"/> and <see cref="ExperienceEdgeQuery.Template"/>.</summary>
    public const string SearchQuery = """
        query MemorithCatalog($root: String!, $template: String!, $language: String!, $first: Int!, $after: String) {
          search(
            where: {
              AND: [
                { name: "_path", value: $root, operator: CONTAINS }
                { name: "_templates", value: $template, operator: CONTAINS }
                { name: "_language", value: $language }
              ]
            }
            first: $first
            after: $after
          ) {
            total
            pageInfo { endCursor hasNext }
            results {
              id
              name
              path
              url { path }
              fields { name jsonValue }
            }
          }
        }
        """;

    private readonly ExperienceEdgeOptions _options;
    private readonly ExperienceEdgeClient _client;
    private readonly ILogger _logger;

    public ExperienceEdgeCatalogSource(
        ExperienceEdgeOptions options,
        IHttpClientFactory httpClientFactory,
        TimeProvider? timeProvider = null,
        ILogger<ExperienceEdgeCatalogSource>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        var errors = options.Validate();
        if (errors.Count > 0)
        {
            throw new ArgumentException($"The Catalog:Edge section is invalid: {string.Join(" ", errors)}", nameof(options));
        }

        _options = options;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _client = new ExperienceEdgeClient(
            httpClientFactory,
            options,
            timeProvider ?? TimeProvider.System,
            _logger);
    }

    public string Name => SourceName;

    public async IAsyncEnumerable<CatalogRecord> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // Linked item id → the ids of the items linking to it, per relation attribute.
        var relations = new Dictionary<string, Dictionary<string, List<string>>>(StringComparer.OrdinalIgnoreCase);

        // Stable: queries with links first, otherwise in the configured order.
        foreach (var query in _options.Queries.OrderBy(q => q.Links.Count > 0 ? 0 : 1))
        {
            var kind = query.Kind!.Trim();
            var normalizer = new EdgeItemNormalizer(_options, query);
            var linkAttributes = query.Links
                .GroupBy(l => l.Field!.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Select(l => l.Attribute!.Trim()).ToList(), StringComparer.OrdinalIgnoreCase);

            var index = 0;
            await foreach (var item in ReadKindAsync(query, kind, cancellationToken).ConfigureAwait(false))
            {
                var location = $"edge:{kind}[{index++}]";
                if (item.ValueKind != JsonValueKind.Object)
                {
                    yield return CatalogRecord.Failed(location, $"result is a JSON {item.ValueKind.ToString().ToLowerInvariant()}, not an object");
                    continue;
                }

                var (record, links) = normalizer.Normalize(item);
                var id = record["id"] is JsonValue idValue && idValue.TryGetValue<string>(out var text) ? text : null;
                if (id is not null)
                {
                    location = $"{location} {id}";
                    foreach (var (field, linkedIds) in links)
                    {
                        foreach (var attribute in linkAttributes[field])
                        {
                            var byTarget = relations.TryGetValue(attribute, out var existing)
                                ? existing
                                : relations[attribute] = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                            foreach (var target in linkedIds)
                            {
                                var sources = byTarget.TryGetValue(target, out var list) ? list : byTarget[target] = [];
                                if (!sources.Contains(id, StringComparer.OrdinalIgnoreCase))
                                {
                                    sources.Add(id);
                                }
                            }
                        }
                    }

                    var linked = false;
                    foreach (var (attribute, byTarget) in relations)
                    {
                        if (byTarget.TryGetValue(id, out var sources))
                        {
                            linked = true;
                            record[attribute] = sources.Count == 1 ? JsonValue.Create(sources[0]) : new JsonArray([.. sources.Select(s => (JsonNode?)JsonValue.Create(s))]);
                        }
                    }

                    if (query.LinkedOnly && !linked)
                    {
                        _logger.LogInformation("Edge {Kind} item {ItemId} is skipped: no linking item reaches it (LinkedOnly).", kind, id);
                        continue;
                    }
                }

                yield return CatalogRecord.Read(location, JsonSerializer.SerializeToElement(record), kind);
            }
        }
    }

    /// <summary>Every result of one kind's query, page by page. Stops on the last page or an empty one.</summary>
    private async IAsyncEnumerable<JsonElement> ReadKindAsync(ExperienceEdgeQuery query, string kind, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var document = string.IsNullOrWhiteSpace(query.Query) ? SearchQuery : query.Query;
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? after = null;
        while (true)
        {
            var variables = new Dictionary<string, object?>
            {
                ["language"] = _options.Language.Trim(),
                ["first"] = _options.PageSize,
                ["after"] = after,
            };
            if (!string.IsNullOrWhiteSpace(query.Root))
            {
                variables["root"] = query.Root.Trim();
            }

            if (!string.IsNullOrWhiteSpace(query.Template))
            {
                variables["template"] = query.Template.Trim();
            }

            var page = await _client.SearchAsync(document, variables, kind, cancellationToken).ConfigureAwait(false);
            foreach (var result in page.Results)
            {
                yield return result;
            }

            if (!page.HasNext || page.Results.Count == 0)
            {
                yield break;
            }

            if (string.IsNullOrEmpty(page.EndCursor) || !cursors.Add(page.EndCursor))
            {
                throw new ExperienceEdgeException(
                    $"Experience Edge said kind '{kind}' has more results but gave {(string.IsNullOrEmpty(page.EndCursor) ? "no cursor" : "a cursor it gave before")}.");
            }

            after = page.EndCursor;
        }
    }
}
