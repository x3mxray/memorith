namespace Memorith.Infrastructure.RecommendationData;

/// <summary>
/// The <c>Recommendation:Jobs</c> configuration section: the scheduled jobs that compute <c>co_purchase</c> and
/// <c>popular_items</c> (the RecommendationJobs worker role).
/// </summary>
public sealed class RecommendationJobsOptions
{
    public const string SectionName = "Recommendation:Jobs";

    /// <summary>Whether this Workers process runs the scheduled jobs (the RecommendationJobs role). Off by default.</summary>
    public bool Enabled { get; set; }

    /// <summary>Names of the tenants to compute (<c>tenant.name</c>). Empty means every tenant.</summary>
    public List<string> Tenants { get; set; } = [];

    /// <summary>Time between scheduled runs.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromHours(6);

    /// <summary>Whether the scheduled jobs also run once right after the worker starts.</summary>
    public bool RunOnStart { get; set; } = true;

    public CoPurchaseJobOptions CoPurchase { get; set; } = new();

    public PopularItemsJobOptions Popular { get; set; } = new();
}

/// <summary><c>Recommendation:Jobs:CoPurchase</c>.</summary>
public sealed class CoPurchaseJobOptions
{
    /// <summary>ORDER signals older than this are ignored.</summary>
    public TimeSpan Lookback { get; set; } = TimeSpan.FromDays(180);

    /// <summary>A pair is kept only when at least this many orders contained both products.</summary>
    public int MinSupport { get; set; } = 2;

    /// <summary>Neighbours kept per product (the strongest first).</summary>
    public int MaxNeighbours { get; set; } = 50;

    /// <summary>
    /// Orders with more distinct products than this (bulk or B2B baskets) are left out of co-purchase entirely,
    /// so they don't link everything with everything. They still count for popular items.
    /// </summary>
    public int MaxBasketSize { get; set; } = 50;
}

/// <summary><c>Recommendation:Jobs:Popular</c>.</summary>
public sealed class PopularItemsJobOptions
{
    /// <summary>Signals older than this are ignored.</summary>
    public TimeSpan Lookback { get; set; } = TimeSpan.FromDays(30);

    /// <summary>Half-life of an event's weight: an event this old counts half as much as one now.</summary>
    public TimeSpan HalfLife { get; set; } = TimeSpan.FromDays(7);

    /// <summary>Weight of a product on an ORDER line.</summary>
    public double OrderWeight { get; set; } = 5;

    /// <summary>Weight of an add-to-cart (ADD).</summary>
    public double AddWeight { get; set; } = 3;

    /// <summary>Weight of a product view (VIEW).</summary>
    public double ViewWeight { get; set; } = 1;

    /// <summary>Items kept per scope (the global list and each category list).</summary>
    public int MaxItems { get; set; } = 100;
}
