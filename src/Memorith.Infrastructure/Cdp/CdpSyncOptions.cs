using Memorith.Core.Cdp;

namespace Memorith.Infrastructure.Cdp;

/// <summary>
/// The CDP Sync Worker's part of the <c>Cdp</c> section (architecture §6.2, ADR-0018). The connection settings
/// (<c>Cdp:BaseUrl</c>, <c>Cdp:Events</c>, ...) belong to the CDP client in <c>Memorith.Connectors.Sitecore</c>.
/// </summary>
public sealed class CdpSyncOptions
{
    public const string SectionName = "Cdp";

    /// <summary>The trait sinks for every tenant: <c>event</c> and/or <c>dataExtension</c> (<see cref="CdpTraitSinks"/>).</summary>
    public List<string> Sinks { get; } = [];

    public CdpTraitKeyOptions Traits { get; } = new();

    /// <summary>Per tenant (key: the tenant id as a GUID): a non-empty <c>Sinks</c> list replaces <see cref="Sinks"/>.</summary>
    public Dictionary<string, CdpTenantSyncOptions> Tenants { get; } = new(StringComparer.OrdinalIgnoreCase);

    public CdpSyncRoleOptions Sync { get; } = new();

    /// <summary>The sinks for <paramref name="tenantId"/>, distinct, in configuration order.</summary>
    public IReadOnlyList<string> SinksFor(Guid tenantId)
    {
        var sinks = Tenants.TryGetValue(tenantId.ToString(), out var tenant) && tenant.Sinks.Count > 0 ? tenant.Sinks : Sinks;
        return [.. sinks.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>Every problem with the section, for <c>ValidateOnStart</c>.</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        var all = Sinks.Concat(Tenants.Values.SelectMany(t => t.Sinks)).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim());
        foreach (var sink in all.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!CdpTraitSinks.Known.Contains(sink, StringComparer.OrdinalIgnoreCase))
            {
                errors.Add($"Cdp:Sinks: unknown sink '{sink}'; expected {string.Join(", ", CdpTraitSinks.Known)}.");
            }
        }

        foreach (var key in Tenants.Keys.Where(k => !Guid.TryParse(k, out _)))
        {
            errors.Add($"Cdp:Tenants:{key}: the key must be a tenant id (GUID).");
        }

        if (Sync.RetryDelay <= TimeSpan.Zero || Sync.MaxRetryDelay < Sync.RetryDelay || Sync.TimerInterval <= TimeSpan.Zero || Sync.TimerBatchSize < 1)
        {
            errors.Add("Cdp:Sync needs 0 < RetryDelay ≤ MaxRetryDelay, a positive TimerInterval and TimerBatchSize ≥ 1.");
        }

        return errors;
    }
}

/// <summary><c>Cdp:Traits</c>.</summary>
public sealed class CdpTraitKeyOptions
{
    /// <summary>Put before every trait name: <c>memory</c> + <c>travelParty</c> → <c>memoryTravelParty</c> (ADR-0017).</summary>
    public string Prefix { get; set; } = "memory";
}

/// <summary><c>Cdp:Tenants:{tenantId}</c>.</summary>
public sealed class CdpTenantSyncOptions
{
    public List<string> Sinks { get; } = [];
}

/// <summary><c>Cdp:Sync</c>: the CdpSync worker role.</summary>
public sealed class CdpSyncRoleOptions
{
    /// <summary>Whether this Workers process runs the CDP sync (the CdpSync role). Off by default; needs <c>Cdp:Sinks</c>.</summary>
    public bool Enabled { get; set; }

    /// <summary>The first retry after a failed sync; each further failure doubles it, up to <see cref="MaxRetryDelay"/>.</summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromMinutes(1);

    public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromHours(1);

    /// <summary>How often the retry timer looks for failed syncs that are due.</summary>
    public TimeSpan TimerInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Due syncs handled per timer transaction.</summary>
    public int TimerBatchSize { get; set; } = 500;
}
