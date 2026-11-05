using System.Diagnostics;
using Memorith.Core.Memory;
using Memorith.Core.Messages;
using Memorith.Core.Tenancy;
using Memorith.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Memorith.Infrastructure.Memory;

/// <summary>
/// <see cref="IFactWriter"/> on <see cref="MemorithDbContext"/> and the outbox. Each write is one transaction:
/// lock the guest row (<c>SELECT ... FOR UPDATE</c>, so writes for one guest never interleave with each other or
/// with the extraction write cycle, which takes the same lock), change the fact, add its <see cref="FactAudit"/>
/// row, publish <see cref="MemoryChanged"/>, commit. Explicit adds run through <see cref="FactWriteCycle"/>, the
/// same ADD / UPDATE / DELETE / no-change rules as extraction.
/// </summary>
/// <remarks>
/// The connection uses Aspire's retrying execution strategy, so the transaction runs inside
/// <c>CreateExecutionStrategy().ExecuteAsync</c> and each attempt gets its own DI scope (fresh context and
/// outbox), as event intake does (architecture §6.3). The embedding is computed before the transaction, so no
/// transaction is held open across a model call.
/// </remarks>
internal sealed class FactWriter(
    IServiceScopeFactory scopeFactory,
    MemorithDbContext db,
    FactEmbedder embedder,
    FactWriteCycle writeCycle,
    MemoryTelemetry telemetry,
    TimeProvider clock) : IFactWriter
{
    private const string Explicit = "explicit";

    public async Task<FactWriteResult> AddExplicitAsync(Guid tenantId, Guid guestId, ExplicitFact fact, string actor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fact);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        using var activity = MemoryTelemetry.ActivitySource.StartActivity("memory.facts.add_explicit");
        activity?.SetTag("memorith.tenant_id", tenantId);

        var embedding = await embedder.EmbedAsync(tenantId, fact.Text, cancellationToken).ConfigureAwait(false);
        var strategy = db.Database.CreateExecutionStrategy();
        var result = await strategy.ExecuteAsync(
            (Writer: this, TenantId: tenantId, GuestId: guestId, Fact: fact, Actor: actor, Embedding: embedding),
            static (_, s, ct) => s.Writer.AddAttemptAsync(s.TenantId, s.GuestId, s.Fact, s.Actor, s.Embedding, ct),
            verifySucceeded: null,
            cancellationToken).ConfigureAwait(false);

        Record(activity, result, FactAuditAction.Add);
        return result;
    }

    public async Task<FactWriteResult> EraseAsync(Guid tenantId, Guid guestId, Guid factId, string actor, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        using var activity = MemoryTelemetry.ActivitySource.StartActivity("memory.facts.erase");
        activity?.SetTag("memorith.tenant_id", tenantId);
        activity?.SetTag("memorith.fact_id", factId);

        var strategy = db.Database.CreateExecutionStrategy();
        var result = await strategy.ExecuteAsync(
            (Writer: this, TenantId: tenantId, GuestId: guestId, FactId: factId, Actor: actor),
            static (_, s, ct) => s.Writer.EraseAttemptAsync(s.TenantId, s.GuestId, s.FactId, s.Actor, ct),
            verifySucceeded: null,
            cancellationToken).ConfigureAwait(false);

        Record(activity, result, FactAuditAction.Delete);
        return result;
    }

    private async Task<FactWriteResult> AddAttemptAsync(
        Guid tenantId, Guid guestId, ExplicitFact request, string actor, ReadOnlyMemory<float> embedding, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var (attemptDb, publisher, unitOfWork) = Begin(scope.ServiceProvider, tenantId);
        await attemptDb.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

        // The same rules as the extraction write cycle (no change, UPDATE of a single-valued attribute, DELETE of a
        // contradicted fact, ADD), without vector search or the Consolidation role: an explicit statement is
        // taken as said.
        var now = clock.GetUtcNow();
        var candidate = FactCandidate.Create(
            request.Type, request.Subject, request.Predicate, request.Value, request.Text, request.Confidence, request.ExpiresAt);
        var result = await writeCycle.ApplyAsync(
            attemptDb,
            tenantId,
            guestId,
            [new PlannedFact(candidate, embedding, [], actor)],
            FactSource.Explicit,
            new FactSimilarityThresholds(),
            now,
            ct).ConfigureAwait(false);
        if (result is null)
        {
            return new FactWriteResult(FactWriteOutcome.NotFound, null);
        }

        var applied = result.Applied[0];
        if (result.ChangedFactIds.Count > 0)
        {
            await publisher.PublishAsync(new MemoryChanged(tenantId, guestId, MemoryChangeSource.Explicit, result.ChangedFactIds, now)).ConfigureAwait(false);
            await unitOfWork.CommitAsync(ct).ConfigureAwait(false);
        }

        return applied.Added is { } added
            ? new FactWriteResult(FactWriteOutcome.Added, added)
            : new FactWriteResult(FactWriteOutcome.Unchanged, applied.Target);
    }

    private async Task<FactWriteResult> EraseAttemptAsync(Guid tenantId, Guid guestId, Guid factId, string actor, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var (attemptDb, publisher, unitOfWork) = Begin(scope.ServiceProvider, tenantId);
        await attemptDb.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        if (!await FactWriteCycle.LockGuestAsync(attemptDb, tenantId, guestId, ct).ConfigureAwait(false))
        {
            return new FactWriteResult(FactWriteOutcome.NotFound, null);
        }

        // Not composed (ToList, no further operators), so FOR UPDATE stays at the top level; the tenant is in the SQL.
        var fact = (await attemptDb.MemoryFacts
                .FromSql($"SELECT * FROM memory_fact WHERE id = {factId} AND tenant_id = {tenantId} AND guest_id = {guestId} FOR UPDATE")
                .IgnoreQueryFilters([MemorithDbContext.TenantFilter])
                .AsTracking()
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .SingleOrDefault();
        if (fact is null)
        {
            return new FactWriteResult(FactWriteOutcome.NotFound, null);
        }

        if (fact.Status == FactStatus.Erased)
        {
            return new FactWriteResult(FactWriteOutcome.AlreadyErased, fact);
        }

        if (!MemoryFact.CanTransition(fact.Status, FactStatus.Erased))
        {
            return new FactWriteResult(FactWriteOutcome.NotErasable, fact);
        }

        var now = clock.GetUtcNow();
        fact.Erase(now);

        // Forgetting means the content is gone everywhere: earlier audit rows of this fact keep who, what action
        // and when, but lose their snapshots, and the DELETE row records no "before".
        await attemptDb.FactAudits
            .Where(a => a.TenantId == tenantId && a.FactId == factId)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.Before, (string?)null).SetProperty(a => a.After, (string?)null), ct)
            .ConfigureAwait(false);
        attemptDb.FactAudits.Add(FactAudit.For(fact, FactAuditAction.Delete, before: null, actor, [], now));
        await publisher.PublishAsync(new MemoryChanged(tenantId, guestId, MemoryChangeSource.Explicit, [fact.Id], now)).ConfigureAwait(false);
        await unitOfWork.CommitAsync(ct).ConfigureAwait(false);
        return new FactWriteResult(FactWriteOutcome.Erased, fact);
    }

    private static (MemorithDbContext Db, IMessagePublisher Publisher, IUnitOfWork UnitOfWork) Begin(IServiceProvider services, Guid tenantId)
    {
        services.GetRequiredService<TenantContext>().SetTenant(tenantId);
        return (
            services.GetRequiredService<MemorithDbContext>(),
            services.GetRequiredService<IMessagePublisher>(),
            services.GetRequiredService<IUnitOfWork>());
    }

    private void Record(Activity? activity, FactWriteResult result, FactAuditAction action)
    {
        var outcome = result.Outcome switch
        {
            FactWriteOutcome.Added => "added",
            FactWriteOutcome.Unchanged => "unchanged",
            FactWriteOutcome.Erased => "erased",
            FactWriteOutcome.AlreadyErased => "already_erased",
            FactWriteOutcome.NotFound => "not_found",
            _ => "not_erasable",
        };
        activity?.SetTag("memorith.memory.outcome", outcome);
        if (result.Fact is { } fact)
        {
            activity?.SetTag("memorith.fact_id", fact.Id);
        }

        // Adds, updates and reinforcements are counted by the write cycle itself.
        if (action == FactAuditAction.Delete && result.Outcome == FactWriteOutcome.Erased)
        {
            telemetry.FactsWritten.Add(
                1,
                new KeyValuePair<string, object?>("action", "delete"),
                new KeyValuePair<string, object?>("source", Explicit));
        }
    }
}
