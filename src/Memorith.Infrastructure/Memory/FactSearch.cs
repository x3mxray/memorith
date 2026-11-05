using Memorith.Core.Memory;
using Memorith.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Pgvector;

namespace Memorith.Infrastructure.Memory;

/// <summary>A fact found by <see cref="FactSearch"/> with its cosine similarity to the query (1 = same direction).</summary>
public sealed record FactSearchHit(MemoryFact Fact, double Score);

/// <summary>
/// Semantic search over one guest's active facts: cosine distance on <c>memory_fact.embedding</c>
/// (<c>embedding &lt;=&gt; @q</c>, raw SQL because the domain keeps the vector as <c>ReadOnlyMemory&lt;float&gt;</c>),
/// filtered by tenant, guest and status.
/// </summary>
public sealed class FactSearch(MemorithDbContext db)
{
    public Task<IReadOnlyList<FactSearchHit>> SearchAsync(
        Guid tenantId, Guid guestId, ReadOnlyMemory<float> query, int limit, double? minScore, CancellationToken cancellationToken = default) =>
        SearchAsync(db, tenantId, guestId, query, limit, minScore, cancellationToken);

    /// <summary>The same search on a given context (a Wolverine handler's own <see cref="MemorithDbContext"/>).</summary>
    internal static async Task<IReadOnlyList<FactSearchHit>> SearchAsync(
        MemorithDbContext db, Guid tenantId, Guid guestId, ReadOnlyMemory<float> query, int limit, double? minScore, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        using var activity = MemoryTelemetry.ActivitySource.StartActivity("memory.facts.search");
        activity?.SetTag("memorith.tenant_id", tenantId);

        var vector = new Vector(query);
        // Cosine distance is 0..2 (similarity 1..-1); without a threshold every distance qualifies.
        var maxDistance = minScore is { } min ? 1.0 - min : 2.0;
        var rows = await db.Database
            .SqlQuery<FactDistance>($"""
                SELECT id AS "Id", (embedding <=> {vector}) AS "Distance"
                FROM memory_fact
                WHERE tenant_id = {tenantId} AND guest_id = {guestId} AND status = 'active' AND embedding IS NOT NULL
                  AND (embedding <=> {vector}) <= {maxDistance}
                ORDER BY embedding <=> {vector}
                LIMIT {limit}
                """)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        if (rows.Count == 0)
        {
            activity?.SetTag("memorith.memory.hits", 0);
            return [];
        }

        var ids = rows.Select(r => r.Id).ToList();
        var facts = await db.MemoryFacts.AsNoTracking()
            .Where(f => f.TenantId == tenantId && ids.Contains(f.Id))
            .ToDictionaryAsync(f => f.Id, cancellationToken)
            .ConfigureAwait(false);

        var hits = rows
            .Where(r => facts.ContainsKey(r.Id))
            .Select(r => new FactSearchHit(facts[r.Id], Math.Round(1.0 - r.Distance, 6)))
            .ToList();
        activity?.SetTag("memorith.memory.hits", hits.Count);
        return hits;
    }
}

/// <summary>A row of the distance query (an unmapped <c>SqlQuery</c> type).</summary>
internal sealed class FactDistance
{
    public Guid Id { get; set; }

    public double Distance { get; set; }
}
