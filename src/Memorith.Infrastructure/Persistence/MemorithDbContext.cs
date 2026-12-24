using System.Reflection;
using Memorith.Core.Access;
using Memorith.Core.Behaviour;
using Memorith.Core.Catalog;
using Memorith.Core.Guests;
using Memorith.Core.Ingestion;
using Memorith.Core.Memory;
using Memorith.Core.RecommendationData;
using Memorith.Core.Signals;
using Memorith.Core.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace Memorith.Infrastructure.Persistence;

/// <summary>
/// The Memorith system of record (PostgreSQL + pgvector). Table and column names are snake_case.
/// Every <see cref="ITenantOwned"/> entity gets the <see cref="TenantFilter"/> query filter, and
/// <see cref="SaveChanges(bool)"/> refuses writes for a tenant other than the current one.
/// </summary>
public class MemorithDbContext(DbContextOptions<MemorithDbContext> options, ITenantContext tenantContext)
    : DbContext(options)
{
    /// <summary>
    /// Name of the tenant query filter. Cross-tenant system jobs opt out explicitly with
    /// <c>IgnoreQueryFilters([MemorithDbContext.TenantFilter])</c>.
    /// </summary>
    public const string TenantFilter = "tenant";

    private static readonly MethodInfo ApplyTenantFilterMethod =
        typeof(MemorithDbContext).GetMethod(nameof(ApplyTenantFilter), BindingFlags.NonPublic | BindingFlags.Instance)!;

    public DbSet<Tenant> Tenants => Set<Tenant>();

    public DbSet<Guest> Guests => Set<Guest>();

    public DbSet<IdentityLink> IdentityLinks => Set<IdentityLink>();

    public DbSet<Consent> Consents => Set<Consent>();

    public DbSet<Signal> Signals => Set<Signal>();

    public DbSet<ApiClient> ApiClients => Set<ApiClient>();

    internal DbSet<SignalDedupeEntry> SignalDedupe => Set<SignalDedupeEntry>();

    public DbSet<MemoryFact> MemoryFacts => Set<MemoryFact>();

    public DbSet<FactAudit> FactAudits => Set<FactAudit>();

    public DbSet<Product> Products => Set<Product>();

    public DbSet<ProductEmbedding> ProductEmbeddings => Set<ProductEmbedding>();

    public DbSet<BehaviourAggregate> BehaviourAggregates => Set<BehaviourAggregate>();

    public DbSet<GuestActivity> GuestActivities => Set<GuestActivity>();

    public DbSet<ExtractionBatch> ExtractionBatches => Set<ExtractionBatch>();

    public DbSet<CoPurchase> CoPurchases => Set<CoPurchase>();

    public DbSet<PopularItems> PopularItems => Set<PopularItems>();

    public DbSet<Profiles.GuestProfileEntry> GuestProfiles => Set<Profiles.GuestProfileEntry>();

    public DbSet<Cdp.CdpSyncState> CdpSyncStates => Set<Cdp.CdpSyncState>();

    /// <summary>Guests' segment memberships over time, for the Insights API (T4d.9).</summary>
    public DbSet<Insights.TraitMembershipPeriod> TraitMemberships => Set<Insights.TraitMembershipPeriod>();

    /// <summary>GDPR erasure requests; with the erased guest row, the tombstone (T5.1).</summary>
    public DbSet<ErasureRequest> ErasureRequests => Set<ErasureRequest>();

    /// <summary>Staff access to guest data (Memorith Admin). Append-only: add rows, never change them.</summary>
    public DbSet<AdminAccessLogEntry> AdminAccessLog => Set<AdminAccessLogEntry>();

    /// <summary>
    /// The tenant the query filter compares against. Read per query, so it is parameterized and
    /// follows the scope's <see cref="ITenantContext"/>. With no tenant set, filtered queries return nothing.
    /// </summary>
    internal Guid? CurrentTenantId => tenantContext.TenantId;

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        EnforceTenantOnWrites();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        EnforceTenantOnWrites();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.HasPostgresExtension("vector");
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(MemorithDbContext).Assembly);

        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            if (typeof(ITenantOwned).IsAssignableFrom(entityType.ClrType))
            {
                ApplyTenantFilterMethod.MakeGenericMethod(entityType.ClrType).Invoke(this, [modelBuilder]);
            }
        }
    }

    private void ApplyTenantFilter<TEntity>(ModelBuilder modelBuilder)
        where TEntity : class, ITenantOwned =>
        modelBuilder.Entity<TEntity>().HasQueryFilter(TenantFilter, e => e.TenantId == CurrentTenantId);

    private void EnforceTenantOnWrites()
    {
        var current = tenantContext.TenantId;
        foreach (var entry in ChangeTracker.Entries<ITenantOwned>())
        {
            if (entry.State is EntityState.Unchanged or EntityState.Detached)
            {
                continue;
            }

            var tenantId = entry.Entity.TenantId;
            if (tenantId == Guid.Empty)
            {
                throw new InvalidOperationException(
                    $"{entry.Metadata.ClrType.Name} has no tenant_id; every tenant-owned row needs one.");
            }

            if (current is { } expected && tenantId != expected)
            {
                throw new InvalidOperationException(
                    $"Refusing to write {entry.Metadata.ClrType.Name} for tenant {tenantId} from a scope running for tenant {expected}.");
            }
        }
    }
}
