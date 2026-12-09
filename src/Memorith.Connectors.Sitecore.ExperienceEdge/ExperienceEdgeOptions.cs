namespace Memorith.Connectors.Sitecore.ExperienceEdge;

/// <summary>
/// The <c>Catalog:Edge</c> section: where the Experience Edge Delivery API is and which items make up the catalog
/// (T4d.3). Authenticate with either <see cref="ApiKey"/> (the <c>sc_apikey</c> header) or <see cref="ContextId"/>
/// (the <c>sitecoreContextId</c> query parameter); both are secrets, so keep them in user-secrets or the environment.
/// </summary>
public sealed class ExperienceEdgeOptions
{
    /// <summary>The Delivery GraphQL endpoint used with an API key.</summary>
    public const string DeliveryEndpoint = "https://edge.sitecorecloud.io/api/graphql/v1";

    /// <summary>The endpoint used with a context ID (the same one the Content SDK calls).</summary>
    public const string ContextEndpoint = "https://edge-platform.sitecorecloud.io/v1/content/api/graphql/v1";

    /// <summary>Experience Edge returns at most 1,000 entities per request.</summary>
    public const int MaxPageSize = 1000;

    /// <summary>
    /// The GraphQL endpoint. Null uses <see cref="ContextEndpoint"/> with a context ID, else <see cref="DeliveryEndpoint"/>.
    /// </summary>
    public string? Endpoint { get; set; }

    /// <summary>A Delivery API key, sent as the <c>sc_apikey</c> header.</summary>
    public string? ApiKey { get; set; }

    /// <summary>A (live) context ID, sent as the <c>sitecoreContextId</c> query parameter. Use this or <see cref="ApiKey"/>.</summary>
    public string? ContextId { get; set; }

    /// <summary>The content language, matched against <c>_language</c>.</summary>
    public string Language { get; set; } = "en";

    /// <summary>
    /// Items per request (<c>first</c>), 1 to 1,000. Each item carries all its fields, so a large page can exceed
    /// Edge's query complexity limit; lower it if Edge answers "query is too complex".
    /// </summary>
    public int PageSize { get; set; } = 50;

    /// <summary>Timeout of one HTTP attempt.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    public ExperienceEdgeRetryOptions Retry { get; set; } = new();

    /// <summary>
    /// Camel-case the Sitecore field names (<c>ShortDescription</c> → <c>shortDescription</c>, <c>DirectFromDXB</c> →
    /// <c>directFromDXB</c>), so Edge records look like a JSON feed and share its field map. Spaces are removed first.
    /// </summary>
    public bool CamelCaseFieldNames { get; set; } = true;

    /// <summary>
    /// How item ids (the record id, linked ids and relation attributes) are written: <c>D</c> (default,
    /// <c>6a1f…-…</c>, lower case with dashes, as the Content SDK gives a page's item id) or <c>N</c> (32 digits, no dashes).
    /// </summary>
    public string IdFormat { get; set; } = "D";

    /// <summary>One query per item kind. Queries that define <see cref="ExperienceEdgeQuery.Links"/> run first.</summary>
    public List<ExperienceEdgeQuery> Queries { get; } = [];

    /// <summary>The endpoint to call, with the context ID in the query string when one is set.</summary>
    public Uri ResolveEndpoint()
    {
        var hasContext = !string.IsNullOrWhiteSpace(ContextId);
        var endpoint = string.IsNullOrWhiteSpace(Endpoint) ? (hasContext ? ContextEndpoint : DeliveryEndpoint) : Endpoint.Trim();
        if (!hasContext)
        {
            return new Uri(endpoint, UriKind.Absolute);
        }

        var separator = endpoint.Contains('?', StringComparison.Ordinal) ? '&' : '?';
        return new Uri($"{endpoint}{separator}sitecoreContextId={Uri.EscapeDataString(ContextId!.Trim())}", UriKind.Absolute);
    }

    /// <summary>Every configuration error; empty when the section is usable.</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        var hasKey = !string.IsNullOrWhiteSpace(ApiKey);
        var hasContext = !string.IsNullOrWhiteSpace(ContextId);
        if (hasKey == hasContext)
        {
            errors.Add("Set exactly one of Catalog:Edge:ApiKey and Catalog:Edge:ContextId.");
        }

        if (!string.IsNullOrWhiteSpace(Endpoint) && !Uri.TryCreate(Endpoint.Trim(), UriKind.Absolute, out _))
        {
            errors.Add($"Catalog:Edge:Endpoint '{Endpoint}' is not an absolute URL.");
        }

        if (string.IsNullOrWhiteSpace(Language))
        {
            errors.Add("Catalog:Edge:Language is required.");
        }

        if (PageSize is < 1 or > MaxPageSize)
        {
            errors.Add($"Catalog:Edge:PageSize must be between 1 and {MaxPageSize}.");
        }

        if (Timeout <= TimeSpan.Zero)
        {
            errors.Add("Catalog:Edge:Timeout must be positive.");
        }

        if (Retry.MaxAttempts < 1 || Retry.BaseDelay < TimeSpan.Zero || Retry.MaxDelay < Retry.BaseDelay)
        {
            errors.Add("Catalog:Edge:Retry needs MaxAttempts >= 1 and 0 <= BaseDelay <= MaxDelay.");
        }

        if (IdFormat is not ("D" or "N"))
        {
            errors.Add($"Catalog:Edge:IdFormat must be D or N, not '{IdFormat}'.");
        }

        if (Queries.Count == 0)
        {
            errors.Add("Catalog:Edge:Queries is empty: configure one query per item kind.");
        }

        for (var i = 0; i < Queries.Count; i++)
        {
            var query = Queries[i];
            var name = $"Catalog:Edge:Queries:{i}";
            if (string.IsNullOrWhiteSpace(query.Kind))
            {
                errors.Add($"{name}:Kind is required.");
            }

            if (string.IsNullOrWhiteSpace(query.Query) && (string.IsNullOrWhiteSpace(query.Root) || string.IsNullOrWhiteSpace(query.Template)))
            {
                errors.Add($"{name} needs Root and Template (item ids), or a custom Query.");
            }

            foreach (var link in query.Links)
            {
                if (string.IsNullOrWhiteSpace(link.Field) || string.IsNullOrWhiteSpace(link.Attribute))
                {
                    errors.Add($"{name}:Links needs Field and Attribute on every link.");
                }
            }

            if (query.LinkedOnly && !Queries.Where((other, j) => j != i).Any(other => other.Links.Count > 0))
            {
                errors.Add($"{name}:LinkedOnly needs another query with Links.");
            }
        }

        var kinds = Queries.Where(q => !string.IsNullOrWhiteSpace(q.Kind)).GroupBy(q => q.Kind!.Trim(), StringComparer.OrdinalIgnoreCase);
        errors.AddRange(kinds.Where(g => g.Count() > 1).Select(g => $"Catalog:Edge:Queries has more than one query for kind '{g.Key}'."));
        return errors;
    }
}

/// <summary>The <c>Catalog:Edge:Retry</c> section: backoff on 429, 408, 5xx, timeouts and network errors.</summary>
public sealed class ExperienceEdgeRetryOptions
{
    /// <summary>Attempts per request, the first one included.</summary>
    public int MaxAttempts { get; set; } = 6;

    /// <summary>First backoff; it doubles per attempt (with jitter) unless the response has <c>Retry-After</c>.</summary>
    public TimeSpan BaseDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Longest wait between attempts, also the cap on a <c>Retry-After</c> value.</summary>
    public TimeSpan MaxDelay { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// One item kind's query (<c>Catalog:Edge:Queries:{n}</c>). The generated query finds every item under
/// <see cref="Root"/> (<c>_path</c>) whose template or a base template is <see cref="Template"/> (<c>_templates</c>), in the
/// configured language, and reads all of its fields.
/// </summary>
public sealed class ExperienceEdgeQuery
{
    /// <summary>The item kind of every record this query returns (<c>CatalogRecord.Kind</c>), e.g. <c>destination</c>.</summary>
    public string? Kind { get; set; }

    /// <summary>Id of the item whose descendants are searched, as Edge expects it in a <c>_path</c> filter.</summary>
    public string? Root { get; set; }

    /// <summary>Id of the template (or a base template), as Edge expects it in a <c>_templates</c> filter.</summary>
    public string? Template { get; set; }

    /// <summary>
    /// A custom GraphQL document instead of the generated one, for when the generated query does not fit. It receives
    /// the variables <c>$first: Int!</c>, <c>$after: String</c> and <c>$language: String!</c> (plus <c>$root</c> and
    /// <c>$template</c> when set, as <c>String!</c>) and must return <c>search { pageInfo { endCursor hasNext } results { ... } }</c>.
    /// Results are normalized like the generated query's.
    /// </summary>
    public string? Query { get; set; }

    /// <summary>
    /// The field of a linked item used as the link's text (e.g. <c>Title</c>); unset uses the linked item's display
    /// name, then its name.
    /// </summary>
    public string? LinkLabelField { get; set; }

    /// <summary>
    /// Relations defined by this kind's link fields: each item linked from <see cref="ExperienceEdgeLink.Field"/> gets
    /// this item's id in <see cref="ExperienceEdgeLink.Attribute"/> (a destination's <c>Hotels</c> → each hotel option's
    /// <c>destinationId</c>). The linked items must come from a query that runs later.
    /// </summary>
    public List<ExperienceEdgeLink> Links { get; } = [];

    /// <summary>
    /// Emit only the items that another query's <see cref="Links"/> reach, and skip the rest: the kind is then collected
    /// through the linking items (hotel options through each destination's <c>Hotels</c>), with the root and template
    /// only narrowing the search. Keeps an orphan item that no destination links out of the catalog.
    /// </summary>
    public bool LinkedOnly { get; set; }
}

/// <summary>A link field of one kind that becomes a relation attribute on the linked items.</summary>
public sealed class ExperienceEdgeLink
{
    /// <summary>The Sitecore field (multilist, droplink, ...) holding the links, matched ignoring case.</summary>
    public string? Field { get; set; }

    /// <summary>The attribute written on each linked item: one id, or an array when several items link to it.</summary>
    public string? Attribute { get; set; }
}
