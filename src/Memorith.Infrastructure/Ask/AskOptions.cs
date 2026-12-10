namespace Memorith.Infrastructure.Ask;

/// <summary>
/// The <c>Ask</c> configuration section (T4d.11): answering a visitor's question from the tenant's catalog.
/// Business-neutral: which item kinds and fields the model sees, and which kind links to a parent item's page,
/// are configuration (ADR-0015).
/// </summary>
public sealed class AskOptions
{
    public const string SectionName = "Ask";

    /// <summary>What the visitor sees when no model answer is available (budget used up, provider down, unusable answer, empty catalog).</summary>
    public string FallbackAnswer { get; set; } = "Sorry, I can't answer right now. Please try again in a moment.";

    /// <summary>Longest question, in characters.</summary>
    public int MaxQuestionLength { get; set; } = 500;

    /// <summary>
    /// Most catalog items put in the prompt. The whole catalog is meant to fit (there is no retrieval step); a larger
    /// catalog is cut, with a warning, after the items in catalog order (kind, name, id).
    /// </summary>
    public int MaxItems { get; set; } = 200;

    /// <summary>Most characters of rendered catalog in the prompt (about 4 characters a token); the rest is cut, with a warning.</summary>
    public int MaxCatalogChars { get; set; } = 60_000;

    /// <summary>Longest rendered field value, in characters (longer ones end with an ellipsis).</summary>
    public int MaxValueLength { get; set; } = 400;

    /// <summary>Longest citation snippet, in characters.</summary>
    public int SnippetLength { get; set; } = 200;

    /// <summary>
    /// Most citations the model's <c>sources</c> add beyond the items its answer marks (the closest items of an
    /// uncovered question). Every item the answer marks is always cited.
    /// </summary>
    public int MaxExtraCitations { get; set; } = 3;

    /// <summary>Item kinds the model sees (empty: every kind). Matched ignoring case.</summary>
    public List<string> ItemKinds { get; } = [];

    /// <summary>
    /// Fields shown for items of a kind without its own <see cref="AskKindOptions.Fields"/>. Empty means the kind's
    /// embedding fields, then its filterable attributes, then <c>price</c> (from the <c>Catalog</c> section).
    /// </summary>
    public List<string> Fields { get; } = [];

    /// <summary>Per item kind (<c>Ask:Kinds:{kind}</c>).</summary>
    public Dictionary<string, AskKindOptions> Kinds { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether the numeric settings are in range.</summary>
    public bool IsValid(out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(FallbackAnswer))
        {
            error = "Ask:FallbackAnswer is required.";
        }
        else if (MaxQuestionLength is < 1 or > 2000)
        {
            error = "Ask:MaxQuestionLength must be between 1 and 2000.";
        }
        else if (MaxItems < 1 || MaxCatalogChars < 1000 || MaxValueLength < 20 || SnippetLength < 20 || MaxExtraCitations < 0)
        {
            error = "Ask: MaxItems must be at least 1, MaxCatalogChars at least 1000, MaxValueLength and SnippetLength at least 20, MaxExtraCitations not negative.";
        }

        return error.Length == 0;
    }
}

/// <summary>One item kind's Ask settings (<c>Ask:Kinds:{kind}</c>).</summary>
public sealed class AskKindOptions
{
    /// <summary>The fields shown for the kind, in order: a promoted field (<c>brand</c>, <c>description</c>, <c>categories</c>, <c>price</c>, ...) or an attribute.</summary>
    public List<string> Fields { get; } = [];

    /// <summary>
    /// The attribute that holds the id of the item this one belongs to (for travel, a hotel option's
    /// <c>destinationId</c>). Such an item is shown as belonging to its parent, titled with the parent's name, and
    /// cited with the parent's page, for items that have no page of their own.
    /// </summary>
    public string? Parent { get; set; }
}
