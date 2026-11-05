namespace Memorith.Infrastructure.Catalog;

/// <summary>What a full sync does with stored products that the source no longer has.</summary>
public enum MissingProductPolicy
{
    /// <summary>Leave them as they are (the default): a partial or broken feed never deactivates products.</summary>
    Keep,

    /// <summary>
    /// Mark them inactive (<c>is_active = false</c>, <c>removed_at</c> set) and publish
    /// <c>CatalogChanged(Removed)</c>. Only products from the same source are affected, and nothing is
    /// deactivated when the run had a record it could not identify (a read error or a record without an id).
    /// </summary>
    Deactivate,
}

/// <summary>The <c>Catalog:Sync</c> configuration section (the CatalogSync worker role).</summary>
public sealed class CatalogSyncOptions
{
    public const string SectionName = "Catalog:Sync";

    /// <summary>Whether this Workers process runs the scheduled sync (the CatalogSync role). Off by default.</summary>
    public bool Enabled { get; set; }

    /// <summary>Name of the tenant the catalog belongs to (<c>tenant.name</c>). Required when <see cref="Enabled"/>.</summary>
    public string? Tenant { get; set; }

    /// <summary>Time between scheduled syncs.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>Whether the scheduled sync also runs once right after the worker starts.</summary>
    public bool RunOnStart { get; set; } = true;

    /// <summary>Products upserted per transaction (each transaction also holds their <c>CatalogChanged</c> messages).</summary>
    public int BatchSize { get; set; } = 200;

    /// <summary>Texts sent to the <c>Embedding</c> role per call.</summary>
    public int EmbeddingBatchSize { get; set; } = 100;

    /// <summary>What to do with products missing from a full sync.</summary>
    public MissingProductPolicy MissingProducts { get; set; } = MissingProductPolicy.Keep;
}
