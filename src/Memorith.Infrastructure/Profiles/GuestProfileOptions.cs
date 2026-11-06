namespace Memorith.Infrastructure.Profiles;

/// <summary>
/// The <c>Recommendation:Profile</c> configuration section: the Recommendation Builder's profile update on
/// <c>MemoryChanged</c> (architecture §5.1). Behaviour decay comes from <c>Ingestion:Aggregates</c> and the
/// filterable attributes from <c>Catalog:FilterableAttributes</c>, so both workers read the same settings.
/// </summary>
public sealed class GuestProfileOptions
{
    public const string SectionName = "Recommendation:Profile";

    /// <summary>Whether this Workers process runs the profile builder (the Recommendation role's profile update). On by default.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Most facts in the profile text (highest confidence first).</summary>
    public int MaxFacts { get; set; } = 50;

    /// <summary>Most affinities kept in <c>top_affinities</c>.</summary>
    public int MaxAffinities { get; set; } = 20;

    /// <summary>Most keys per behaviour dimension (brand, category, price band) named in the profile text.</summary>
    public int TopKeysPerDimension { get; set; } = 5;

    /// <summary>The profile text is cut to this many characters before it is embedded.</summary>
    public int MaxTextChars { get; set; } = 4000;

    /// <summary>Extra fact subjects that name a product field or attribute (e.g. <c>colour</c> → <c>color</c>).</summary>
    public Dictionary<string, string> SubjectFields { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The product category a size subject applies to (e.g. <c>shoe_size</c> → <c>Shoes</c>).</summary>
    public Dictionary<string, string> SizeCategories { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>ORDER signals older than this do not count as already bought.</summary>
    public TimeSpan AlreadyBoughtLookback { get; set; } = TimeSpan.FromDays(365);

    /// <summary>Most already-bought SKUs kept (the most recent orders first).</summary>
    public int MaxAlreadyBought { get; set; } = 200;

    /// <summary>
    /// When the embedding cannot be refreshed because the tenant's AI budget is used up, the profile is saved with the
    /// old embedding and new filters, and the embedding is retried after this delay (again and again until it works).
    /// </summary>
    public TimeSpan EmbeddingRetryDelay { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>How often the profile embedding timer looks for deferred embeddings that are due.</summary>
    public TimeSpan TimerInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Due profiles handled per timer transaction.</summary>
    public int TimerBatchSize { get; set; } = 500;
}
