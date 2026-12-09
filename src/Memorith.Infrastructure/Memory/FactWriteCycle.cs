using Memorith.Core.Guests;
using Memorith.Core.Memory;
using Memorith.Core.Verticals;
using Memorith.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Memorith.Infrastructure.Memory;

/// <summary>An active fact found near a candidate before the lock was taken: its id and cosine similarity.</summary>
public sealed record SimilarFactRef(Guid FactId, double Score);

/// <summary>What the <c>Consolidation</c> role decided for an ambiguous candidate.</summary>
/// <param name="Action">ADD, UPDATE, DELETE or no change (never <see cref="FactAction.Ambiguous"/>).</param>
/// <param name="TargetId">The existing fact acted on; null for ADD.</param>
/// <param name="Actor">Audit actor of the decision (<c>{model}/consolidation.v1</c>).</param>
public sealed record ConsolidationVerdict(FactAction Action, Guid? TargetId, string Actor);

/// <summary>
/// A candidate ready for the write cycle: its embedding, the similar active facts found for it, the audit actor
/// and, for a case the rules found ambiguous, the <c>Consolidation</c> verdict.
/// </summary>
public sealed record PlannedFact(FactCandidate Candidate, ReadOnlyMemory<float> Embedding, IReadOnlyList<SimilarFactRef> Similar, string Actor)
{
    public ConsolidationVerdict? Verdict { get; init; }

    /// <summary>Set for a fact carried over from another guest by an identity merge; null for new evidence.</summary>
    public CarriedOverFact? CarriedOver { get; init; }
}

/// <summary>
/// What a fact carried over by an identity merge keeps from the merged guest's fact: its <see cref="FactSource"/>, and
/// when evidence last touched it (<see cref="MemoryFact.UpdatedAt"/>). The write cycle then lets a newer fact of the
/// guest win (<see cref="FactDecisionRules.KeepNewer"/>), and a stored copy holds from <paramref name="StatedAt"/>.
/// </summary>
public sealed record CarriedOverFact(FactSource Source, DateTimeOffset StatedAt);

/// <summary>What the write cycle did with one candidate.</summary>
/// <param name="Candidate">The candidate.</param>
/// <param name="Action">The action applied (ADD, UPDATE, DELETE or no change).</param>
/// <param name="Reason">Why (rule name, or <c>consolidation</c>).</param>
/// <param name="Added">The new fact, when the candidate was stored.</param>
/// <param name="Target">The existing fact superseded, erased, reinforced or matched.</param>
/// <param name="Reinforced">Whether <paramref name="Target"/>'s confidence was raised.</param>
public sealed record AppliedFact(FactCandidate Candidate, FactAction Action, string Reason, MemoryFact? Added, MemoryFact? Target, bool Reinforced);

/// <summary>The outcome of one write cycle.</summary>
public sealed record WriteCycleResult(IReadOnlyList<AppliedFact> Applied)
{
    /// <summary>Every fact the cycle created or changed, for <c>MemoryChanged</c>.</summary>
    public IReadOnlyList<Guid> ChangedFactIds { get; } = [.. Applied
        .SelectMany(a => new[]
        {
            a.Added?.Id,
            a.Action is FactAction.Update or FactAction.Delete || a.Reinforced ? a.Target?.Id : null,
        })
        .OfType<Guid>()
        .Distinct()];
}

/// <summary>
/// The transactional half of the write cycle (architecture §4.3 step 6–7), shared by the extraction pipeline and
/// explicit facts (<see cref="IFactWriter"/>): under a lock on the guest row it re-reads the guest's active facts,
/// decides each candidate with <see cref="FactDecisionRules"/> (using the precomputed <c>Consolidation</c> verdict
/// for ambiguous ones), applies ADD / UPDATE / DELETE / no change through <see cref="MemoryFact"/>'s domain methods
/// and adds one <see cref="FactAudit"/> row per change. It runs inside the caller's transaction and does not save
/// or commit; the caller adds <c>MemoryChanged</c> to the outbox and commits, so everything is one transaction.
/// </summary>
/// <remarks>
/// The guest lock (<c>SELECT ... FOR UPDATE</c> on <c>guest</c>) serializes this with every other writer of the
/// guest's facts, including Memory API writes that run outside the guest-partitioned queue. The active facts are
/// locked too, so the expiry job (which skips locked rows) never expires a fact this cycle is changing.
/// </remarks>
public sealed class FactWriteCycle(MemoryTelemetry telemetry, IVerticalPackProvider packs)
{
    private static readonly string ActiveStatus = SnakeCaseEnumConverter<FactStatus>.ToDatabase(FactStatus.Active);
    private static readonly string ActiveGuest = SnakeCaseEnumConverter<GuestStatus>.ToDatabase(GuestStatus.Active);

    /// <summary>
    /// Applies <paramref name="plan"/> for one guest. Returns null (and changes nothing) when the guest does not
    /// exist in the tenant, is not active or was merged into another guest.
    /// </summary>
    /// <exception cref="InvalidOperationException">No transaction is open on <paramref name="db"/>.</exception>
    public async Task<WriteCycleResult?> ApplyAsync(
        MemorithDbContext db,
        Guid tenantId,
        Guid guestId,
        IReadOnlyList<PlannedFact> plan,
        FactSource source,
        FactSimilarityThresholds thresholds,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(thresholds);
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("The write cycle must run inside a transaction (the guest lock is held until commit).");
        }

        using var activity = MemoryTelemetry.ActivitySource.StartActivity("memory.write_cycle");
        activity?.SetTag("memorith.tenant_id", tenantId);
        activity?.SetTag("memorith.guest_id", guestId);
        activity?.SetTag("memorith.memory.candidates", plan.Count);

        if (!await LockGuestAsync(db, tenantId, guestId, cancellationToken).ConfigureAwait(false))
        {
            activity?.SetTag("memorith.memory.outcome", "guest_not_found");
            return null;
        }

        // Not composed (ToList, no further operators), so FOR UPDATE stays at the top level; the tenant is in the SQL.
        var active = await db.MemoryFacts
            .FromSql($"SELECT * FROM memory_fact WHERE tenant_id = {tenantId} AND guest_id = {guestId} AND status = {ActiveStatus} FOR UPDATE")
            .IgnoreQueryFilters([MemorithDbContext.TenantFilter])
            .AsTracking()
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var predicates = packs.Get(tenantId).Predicates;
        var applied = new List<AppliedFact>(plan.Count);
        foreach (var item in plan)
        {
            var similar = item.Similar
                .Select(s => active.FirstOrDefault(f => f.Id == s.FactId) is { } fact ? new SimilarFact(fact, s.Score) : null)
                .OfType<SimilarFact>()
                .ToList();
            var decision = FactDecisionRules.Decide(item.Candidate, active, similar, thresholds, predicates);
            var actor = item.Actor;
            if (decision.Action == FactAction.Ambiguous)
            {
                (decision, actor) = Resolve(decision, item.Verdict, actor);
            }

            decision = FactDecisionRules.KeepNewer(decision, item.CarriedOver?.StatedAt);
            applied.Add(Apply(db, tenantId, guestId, active, item, decision, actor, item.CarriedOver?.Source ?? source, now));
        }

        var result = new WriteCycleResult(applied);
        activity?.SetTag("memorith.memory.changed", result.ChangedFactIds.Count);
        return result;
    }

    /// <summary>
    /// Locks the guest row for the transaction; false when the guest is missing, not active or merged into another
    /// guest. A merged guest's facts were carried over to the merge target, so nothing may be written to it after
    /// that (Postgres re-checks <c>merged_into</c> after waiting for the row lock).
    /// </summary>
    internal static async Task<bool> LockGuestAsync(MemorithDbContext db, Guid tenantId, Guid guestId, CancellationToken cancellationToken)
    {
        var locked = await db.Database
            .SqlQuery<Guid>($"SELECT id AS \"Value\" FROM guest WHERE id = {guestId} AND tenant_id = {tenantId} AND status = {ActiveGuest} AND merged_into IS NULL FOR UPDATE")
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return locked.Count == 1;
    }

    /// <summary>
    /// Turns an ambiguous decision into the consolidation verdict, when there is one whose target is still one of
    /// the neighbours. Without a usable verdict the candidate is added: nothing is lost, and a later cycle can
    /// still merge it.
    /// </summary>
    internal static (FactDecision Decision, string Actor) Resolve(FactDecision ambiguous, ConsolidationVerdict? verdict, string actor)
    {
        if (verdict is null)
        {
            return (new FactDecision(FactAction.Add, null, "ambiguous_unresolved", []), actor);
        }

        if (verdict.Action == FactAction.Add)
        {
            return (new FactDecision(FactAction.Add, null, "consolidation", []), verdict.Actor);
        }

        var target = ambiguous.Neighbours.FirstOrDefault(f => f.Id == verdict.TargetId);
        if (target is null || verdict.Action == FactAction.Ambiguous)
        {
            return (new FactDecision(FactAction.Add, null, "consolidation_invalid", []), actor);
        }

        return (new FactDecision(verdict.Action, target, "consolidation", []), verdict.Actor);
    }

    private AppliedFact Apply(
        MemorithDbContext db,
        Guid tenantId,
        Guid guestId,
        List<MemoryFact> active,
        PlannedFact item,
        FactDecision decision,
        string actor,
        FactSource source,
        DateTimeOffset now)
    {
        var candidate = item.Candidate;
        var signals = candidate.SignalIds;
        var target = decision.Target;
        var reinforced = false;
        switch (decision.Action)
        {
            // An older statement leaves the newer fact as it is; it is not repeat evidence for it.
            case FactAction.None when target is not null && decision.Reason != FactDecisionRules.OlderEvidence:
            {
                var confidence = FactDecisionRules.Reinforced(target.Confidence, candidate.Confidence);
                if (confidence > target.Confidence)
                {
                    var before = target.ToSnapshotJson();
                    target.Reinforce(confidence, now);
                    db.FactAudits.Add(FactAudit.For(target, FactAuditAction.Reinforce, before, actor, signals, now));
                    Count("reinforce", source);
                    reinforced = true;
                }

                break;
            }

            case FactAction.Delete when target is not null:
            {
                var before = target.ToSnapshotJson();
                target.Erase(now);
                db.FactAudits.Add(FactAudit.For(target, FactAuditAction.Delete, before, actor, signals, now));
                active.Remove(target);
                Count("delete", source);
                break;
            }
        }

        MemoryFact? added = null;
        if (decision.AddsCandidate(candidate))
        {
            added = Create(tenantId, guestId, item, source, now);
            db.MemoryFacts.Add(added);
            db.FactAudits.Add(FactAudit.For(added, FactAuditAction.Add, before: null, actor, signals, now));
            Count("add", source);

            if (decision.Action == FactAction.Update && target is not null)
            {
                var before = target.ToSnapshotJson();
                target.Supersede(added.Id, now);
                db.FactAudits.Add(FactAudit.For(target, FactAuditAction.Update, before, actor, signals, now));
                active.Remove(target);
                Count("update", source);
            }

            active.Add(added);
        }

        return new AppliedFact(candidate, decision.Action, decision.Reason, added, target, reinforced);
    }

    private static MemoryFact Create(Guid tenantId, Guid guestId, PlannedFact item, FactSource source, DateTimeOffset now)
    {
        var c = item.Candidate;
        var fact = MemoryFact.CreateCandidate(
            Guid.CreateVersion7(now),
            tenantId,
            guestId,
            c.Type,
            c.Subject,
            c.Predicate,
            c.Value,
            c.Text,
            c.Confidence,
            source,
            now,
            c.ExpiresAt);

        // Candidate → Validated → Active: the guards (sensitive categories, confidence, instructions) ran before
        // the candidate reached the write cycle; only candidates that passed them are planned. A fact carried over
        // by a merge holds from when it was stated, so later rules and "latest fact" choices see its real age.
        fact.SetAbout(c.About, c.AboutRelation);
        if (!item.Embedding.IsEmpty)
        {
            fact.SetEmbedding(item.Embedding, now);
        }

        fact.Validate(now);
        fact.Activate(item.CarriedOver?.StatedAt ?? now);
        return fact;
    }

    private void Count(string action, FactSource source) =>
        telemetry.FactsWritten.Add(
            1,
            new KeyValuePair<string, object?>("action", action),
            new KeyValuePair<string, object?>("source", SnakeCaseEnumConverter<FactSource>.ToDatabase(source)));
}
