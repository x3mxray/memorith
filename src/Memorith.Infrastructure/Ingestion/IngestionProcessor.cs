using System.Diagnostics;
using Memorith.Core.Behaviour;
using Memorith.Core.Guests;
using Memorith.Core.Ingestion;
using Memorith.Core.Memory;
using Memorith.Core.Messages;
using Memorith.Core.Signals;
using Memorith.Infrastructure.Memory;
using Memorith.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Memorith.Infrastructure.Ingestion;

/// <summary>
/// The Ingestion Worker's logic (architecture §3, §4.2, §4.4, §6.4). Called by the Wolverine handlers in
/// <see cref="SignalReceivedIngestion"/> and its siblings, which run each guest's messages one at a time and in order (partitioned by
/// guest id) inside one transaction on <see cref="MemorithDbContext"/>. Outgoing messages are returned to
/// the handler, so they join that transaction (outbox). No LLM is called here: behaviour becomes scores in
/// code, text is only collected into batches for the Extraction Worker, and a merge carries facts over by rules
/// alone (an ambiguous one is added; a later extraction can still consolidate it).
/// </summary>
public sealed partial class IngestionProcessor(
    IOptions<IngestionOptions> options,
    IOptions<ExtractionOptions> extraction,
    FactWriteCycle writeCycle,
    IngestionTelemetry telemetry,
    TimeProvider clock,
    ILogger<IngestionProcessor> logger)
{
    private const int MaxMergeHops = 10;

    private static readonly string Deferred = SnakeCaseEnumConverter<ExtractionState>.ToDatabase(ExtractionState.Deferred);
    private static readonly string Pending = SnakeCaseEnumConverter<ExtractionState>.ToDatabase(ExtractionState.Pending);
    private static readonly string ActiveFact = SnakeCaseEnumConverter<FactStatus>.ToDatabase(FactStatus.Active);

    private IngestionOptions Options => options.Value;

    /// <summary>
    /// <see cref="SignalReceived"/>: links further identities (merging when one already belongs to another guest),
    /// detects session start, updates behaviour scores, collects text into the guest's batch and closes or
    /// releases batches. Idempotent: a signal already processed is skipped.
    /// </summary>
    public async Task<IReadOnlyList<object>> HandleSignalAsync(SignalReceived message, MemorithDbContext db, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(db);
        using var activity = StartActivity("ingestion.signal", message.TenantId, message.GuestId);
        activity?.SetTag("memorith.signal.kind", KindTag(message.Kind));
        var (outgoing, outcome) = await ProcessSignalAsync(message, db, cancellationToken).ConfigureAwait(false);
        activity?.SetTag("memorith.ingestion.outcome", outcome);
        telemetry.Signal(KindTag(message.Kind), outcome);
        return outgoing;
    }

    /// <summary>
    /// <see cref="IdentityLinked"/> with a merged guest: the merge, in the target guest's partition (architecture
    /// §6.4). Moves the source guest's identity links, signals, behaviour scores (summed), session state and
    /// batches to the target; carries its active facts over through <see cref="FactWriteCycle"/> and moves its fact
    /// history; folds its consent decisions into the target's; releases the target's parked batches and hands moved
    /// batches with pending text to extraction. Publishes <see cref="MemoryChanged"/> (<see cref="MemoryChangeSource.Merge"/>)
    /// for the target, which rebuilds its profile and CDP traits, and for the source when it still has a profile, which
    /// removes it. All of it is one transaction. Idempotent: a second run finds nothing to move.
    /// </summary>
    public async Task<IReadOnlyList<object>> HandleIdentityLinkedAsync(IdentityLinked message, MemorithDbContext db, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(db);
        if (message.MergedGuestId is not { } sourceId)
        {
            // A new identity for the guest; already stored and acted on by the signal handler.
            return [];
        }

        using var activity = StartActivity("ingestion.merge", message.TenantId, message.GuestId);
        activity?.SetTag("memorith.merge.source_guest_id", sourceId);

        var target = await db.Guests.AsTracking().FirstOrDefaultAsync(g => g.Id == message.GuestId, cancellationToken).ConfigureAwait(false);
        if (target is null)
        {
            LogMergeSkipped(logger, sourceId, message.GuestId, "target guest not found");
            return [];
        }

        if (target.MergedInto is not null)
        {
            // The target was itself merged further since; the data goes to the end of the chain.
            var final = await FinalGuestAsync(db, target.Id, cancellationToken).ConfigureAwait(false);
            return [message with { GuestId = final }];
        }

        if (await FinalGuestAsync(db, sourceId, cancellationToken).ConfigureAwait(false) != target.Id)
        {
            LogMergeSkipped(logger, sourceId, target.Id, "the source guest is not merged into the target");
            return [];
        }

        var now = clock.GetUtcNow();
        var tenantId = message.TenantId;
        var moved = await MergeAsync(db, tenantId, sourceId, target.Id, now, cancellationToken).ConfigureAwait(false);
        var facts = await CarryFactsOverAsync(db, tenantId, sourceId, target.Id, now, cancellationToken).ConfigureAwait(false);
        var consents = await FoldConsentAsync(db, tenantId, sourceId, target.Id, cancellationToken).ConfigureAwait(false);
        var outgoing = new List<object>();
        await ReleaseParkedAsync(db, tenantId, target.Id, "merge", now, outgoing, cancellationToken).ConfigureAwait(false);
        await CloseMovedBatchesAsync(db, moved.OpenBatches, target.Id, now, outgoing, cancellationToken).ConfigureAwait(false);
        await HandOverReadyBatchesAsync(db, moved.ReadyBatches, target.Id, now, outgoing, cancellationToken).ConfigureAwait(false);
        activity?.SetTag("memorith.merge.signals_moved", moved.Signals);
        activity?.SetTag("memorith.merge.aggregates_moved", moved.Aggregates);
        activity?.SetTag("memorith.merge.facts_carried", facts.Carried);
        activity?.SetTag("memorith.merge.facts_changed", facts.Changed.Count);

        if (moved.Any || facts.Any || consents > 0)
        {
            telemetry.Merged();
            outgoing.Add(new MemoryChanged(tenantId, target.Id, MemoryChangeSource.Merge, facts.Changed, now));
        }

        if (await db.GuestProfiles.AnyAsync(p => p.GuestId == sourceId, cancellationToken).ConfigureAwait(false))
        {
            // The profile builder removes a merged guest's profile when it handles a change for it.
            outgoing.Add(new MemoryChanged(tenantId, sourceId, MemoryChangeSource.Merge, [], now));
        }

        return outgoing;
    }

    /// <summary>
    /// <see cref="ExtractionBatchDue"/> from the batch timer: closes the batch if its session ended or it reached
    /// its maximum age, otherwise re-arms its due time (new activity moved it).
    /// </summary>
    public async Task<IReadOnlyList<object>> HandleBatchDueAsync(ExtractionBatchDue message, MemorithDbContext db, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(db);
        using var activity = StartActivity("ingestion.batch_due", message.TenantId, message.GuestId);
        activity?.SetTag("memorith.batch.id", message.BatchId);

        var batch = await db.ExtractionBatches.AsTracking().FirstOrDefaultAsync(b => b.Id == message.BatchId, cancellationToken).ConfigureAwait(false);
        if (batch is null || batch.Status != ExtractionBatchStatus.Open || batch.GuestId != message.GuestId)
        {
            // Already closed, or moved by a merge (which closes it).
            return [];
        }

        var guest = await db.Guests.FirstOrDefaultAsync(g => g.Id == message.GuestId, cancellationToken).ConfigureAwait(false);
        if (guest is null || guest.MergedInto is not null || guest.Status != GuestStatus.Active)
        {
            return [];
        }

        var now = clock.GetUtcNow();
        var window = Options.Window;
        var outgoing = new List<object>();
        if (batch.CloseReasonAt(now, window) is { } reason)
        {
            var state = await db.GuestActivities.FirstOrDefaultAsync(a => a.GuestId == guest.Id, cancellationToken).ConfigureAwait(false);
            await CloseAsync(db, batch, reason, now, forceEager: false, state, outgoing, cancellationToken).ConfigureAwait(false);
            activity?.SetTag("memorith.batch.close_reason", ReasonTag(reason));
        }
        else
        {
            batch.Rearm(window.DueAt(batch.OpenedAt, batch.LastActivityAt));
        }

        return outgoing;
    }

    private async Task<(IReadOnlyList<object> Outgoing, string Outcome)> ProcessSignalAsync(
        SignalReceived message, MemorithDbContext db, CancellationToken cancellationToken)
    {
        var signal = await db.Signals.AsTracking()
            .FirstOrDefaultAsync(s => s.Id == message.SignalId && s.OccurredAt == message.OccurredAt, cancellationToken)
            .ConfigureAwait(false);
        if (signal is null)
        {
            LogSignalMissing(logger, message.SignalId);
            return ([], "skipped");
        }

        if (signal.ProcessedAt is not null)
        {
            return ([], "duplicate");
        }

        var guest = await db.Guests.AsTracking().FirstOrDefaultAsync(g => g.Id == message.GuestId, cancellationToken).ConfigureAwait(false);
        if (guest is null)
        {
            return ([], "skipped");
        }

        if (guest.MergedInto is not null)
        {
            // Merged away: handle the signal in the merge target's partition (after the merge itself, which was
            // published there first), so the target's data is only ever written by its own handlers.
            var final = await FinalGuestAsync(db, guest.Id, cancellationToken).ConfigureAwait(false);
            return ([message with { GuestId = final }], "forwarded");
        }

        var now = clock.GetUtcNow();
        if (guest.Status != GuestStatus.Active)
        {
            signal.MarkProcessed(now);
            return ([], "skipped");
        }

        if (signal.GuestId != guest.Id)
        {
            // Stored for a guest that has since been merged into this one, before the merge moved it.
            if (await FinalGuestAsync(db, signal.GuestId, cancellationToken).ConfigureAwait(false) != guest.Id)
            {
                LogSignalMismatch(logger, signal.Id, guest.Id);
                return ([], "skipped");
            }

            await db.Database.ExecuteSqlAsync(
                $"UPDATE signal SET guest_id = {guest.Id} WHERE tenant_id = {message.TenantId} AND id = {signal.Id} AND occurred_at = {signal.OccurredAt}",
                cancellationToken).ConfigureAwait(false);
        }

        var payload = SignalPayload.Parse(signal.Payload);
        var outgoing = new List<object>();

        // 1. Further identities (email hash, OrderCloud user).
        var identities = await LinkIdentitiesAsync(db, guest, payload, signal.OccurredAt, outgoing, cancellationToken).ConfigureAwait(false);
        if (identities.MergeInto is { } mergeTarget)
        {
            // The identity belongs to another guest: this guest is merged into it. The merge runs in the target's
            // partition (IdentityLinked first), then this signal is handled there.
            guest.MergeInto(mergeTarget.GuestId);
            outgoing.Add(new IdentityLinked(message.TenantId, mergeTarget.GuestId, mergeTarget.LinkId, mergeTarget.Kind, guest.Id, now));
            outgoing.Add(message with { GuestId = mergeTarget.GuestId });
            LogMerging(logger, guest.Id, mergeTarget.GuestId);
            return (outgoing, "merged");
        }

        // 2. Session.
        var state = await db.GuestActivities.AsTracking().FirstOrDefaultAsync(a => a.GuestId == guest.Id, cancellationToken).ConfigureAwait(false);
        if (state is null)
        {
            state = new GuestActivity(message.TenantId, guest.Id);
            db.GuestActivities.Add(state);
        }

        var window = Options.Window;
        var openBatch = await OpenBatchAsync(db, guest.Id, cancellationToken).ConfigureAwait(false);
        var returning = false;
        if (SessionRules.StartsNewSession(state.LastActivityAt, state.ExternalSessionId, signal.OccurredAt, payload.SessionId, window.InactivityGap))
        {
            returning = state.SessionCount > 0;
            if (openBatch is not null)
            {
                // The previous session ended. A returning guest's text is extracted at once in OnReturn mode.
                await CloseAsync(db, openBatch, BatchCloseReason.SessionEnd, now, forceEager: returning, state, outgoing, cancellationToken).ConfigureAwait(false);
                openBatch = null;
            }

            // Always Memorith's own id: it travels in SessionStarted, and message bodies stay in Wolverine's tables for a
            // while after handling, so they carry no site identifier (the site's session id is kept on the row only, where
            // erasure deletes it).
            var sessionId = Guid.CreateVersion7(signal.OccurredAt).ToString("N");
            state.StartSession(sessionId, payload.SessionId, signal.OccurredAt);
            outgoing.Add(new SessionStarted(message.TenantId, guest.Id, state.SessionId, signal.OccurredAt));
            telemetry.SessionStarted();
        }
        else
        {
            state.Touch(signal.OccurredAt);
        }

        // 3. Behaviour scores (code only, never an LLM).
        if (!signal.Kind.IsText() && await UpdateAggregatesAsync(db, message.TenantId, guest.Id, signal, payload, cancellationToken).ConfigureAwait(false))
        {
            outgoing.Add(new MemoryChanged(message.TenantId, guest.Id, MemoryChangeSource.Behaviour, [], now));
        }

        // 4. OnReturn releases: a return visit, an identity or a purchase.
        if (signal.Kind == SignalKind.Order)
        {
            state.MarkOrdered();
        }

        var trigger = signal.Kind == SignalKind.Order ? "order"
            : signal.Kind == SignalKind.Identity || identities.NewKnownIdentity ? "identity"
            : returning ? "return"
            : null;
        if (trigger is not null)
        {
            await ReleaseParkedAsync(db, message.TenantId, guest.Id, trigger, now, outgoing, cancellationToken).ConfigureAwait(false);
        }

        // 5. Text goes into the guest's batch; any signal keeps the batch's session alive.
        if (signal.Kind.IsText())
        {
            if (openBatch is null)
            {
                openBatch = new ExtractionBatch(Guid.CreateVersion7(now), message.TenantId, guest.Id, signal.OccurredAt);
                db.ExtractionBatches.Add(openBatch);
            }

            openBatch.Add(signal.Id, signal.OccurredAt, window);
            if (openBatch.SignalIds.Count >= window.MaxSignals)
            {
                await CloseAsync(db, openBatch, BatchCloseReason.MaxSignals, now, forceEager: false, state, outgoing, cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            openBatch?.Touch(signal.OccurredAt, window);
        }

        guest.MarkSeen(signal.OccurredAt);
        signal.MarkProcessed(now);
        return (outgoing, "processed");
    }

    private async Task<IdentityOutcome> LinkIdentitiesAsync(
        MemorithDbContext db, Guest guest, SignalPayload payload, DateTimeOffset at, List<object> outgoing, CancellationToken cancellationToken)
    {
        var newKnown = false;
        foreach (var (kind, value) in payload.Identities)
        {
            var existing = await FindLinkAsync(db, kind, value, cancellationToken).ConfigureAwait(false);
            if (existing is null)
            {
                var linkId = Guid.CreateVersion7(at);
                var kindName = kind.Name;
                var claimed = await db.Database.ExecuteSqlAsync(
                    $"""
                    INSERT INTO identity_link (id, tenant_id, guest_id, kind, value, created_at)
                    VALUES ({linkId}, {guest.TenantId}, {guest.Id}, {kindName}, {value}, {at})
                    ON CONFLICT (tenant_id, kind, value) DO NOTHING
                    """,
                    cancellationToken).ConfigureAwait(false);
                if (claimed == 1)
                {
                    outgoing.Add(new IdentityLinked(guest.TenantId, guest.Id, linkId, kind, null, clock.GetUtcNow()));
                    telemetry.IdentityLinked(kindName);
                    newKnown = true;
                    continue;
                }

                // Another guest claimed it concurrently.
                existing = await FindLinkAsync(db, kind, value, cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("The identity link that won the race is not visible.");
            }

            var owner = await FinalGuestAsync(db, existing.Value.GuestId, cancellationToken).ConfigureAwait(false);
            if (owner == guest.Id)
            {
                continue;
            }

            var ownerStatus = await db.Guests.Where(g => g.Id == owner).Select(g => (GuestStatus?)g.Status)
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (ownerStatus != GuestStatus.Active)
            {
                LogMergeSkipped(logger, guest.Id, owner, "the identity's guest is not active");
                continue;
            }

            return new IdentityOutcome(newKnown, new MergeTarget(owner, existing.Value.Id, kind));
        }

        return new IdentityOutcome(newKnown, null);
    }

    private static async Task<(Guid Id, Guid GuestId)?> FindLinkAsync(MemorithDbContext db, IdentityKind kind, string value, CancellationToken cancellationToken)
    {
        var link = await db.IdentityLinks
            .Where(l => l.Kind == kind && l.Value == value)
            .Select(l => new { l.Id, l.GuestId })
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return link is null ? null : (link.Id, link.GuestId);
    }

    /// <summary>Follows <c>merged_into</c> to the guest that finally holds the data.</summary>
    private static async Task<Guid> FinalGuestAsync(MemorithDbContext db, Guid guestId, CancellationToken cancellationToken)
    {
        var current = guestId;
        for (var hop = 0; hop < MaxMergeHops; hop++)
        {
            var next = await db.Guests.Where(g => g.Id == current).Select(g => g.MergedInto)
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (next is not { } target)
            {
                return current;
            }

            current = target;
        }

        throw new InvalidOperationException($"Guest {guestId} has a merge chain longer than {MaxMergeHops} hops.");
    }

    private static Task<ExtractionBatch?> OpenBatchAsync(MemorithDbContext db, Guid guestId, CancellationToken cancellationToken) =>
        db.ExtractionBatches.AsTracking()
            .FirstOrDefaultAsync(b => b.GuestId == guestId && b.Status == ExtractionBatchStatus.Open, cancellationToken);

    /// <summary>Adds the signal's weight to every brand, category, product and price band it touches.</summary>
    /// <returns>True when at least one score rose through its threshold.</returns>
    private async Task<bool> UpdateAggregatesAsync(
        MemorithDbContext db, Guid tenantId, Guid guestId, Signal signal, SignalPayload payload, CancellationToken cancellationToken)
    {
        var aggregates = Options.Aggregates;
        var weight = aggregates.Weights.For(signal.Kind);
        if (weight <= 0)
        {
            return false;
        }

        var keys = await DimensionKeysAsync(db, payload, aggregates.EffectivePriceBands, cancellationToken).ConfigureAwait(false);
        if (keys.Count == 0)
        {
            return false;
        }

        var keyValues = keys.Select(k => k.Key).Distinct(StringComparer.Ordinal).ToList();
        var existing = await db.BehaviourAggregates.AsTracking()
            .Where(a => a.GuestId == guestId && keyValues.Contains(a.Key))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var crossed = false;
        foreach (var (dimension, key) in keys)
        {
            var settings = aggregates.For(dimension);
            var aggregate = existing.FirstOrDefault(a => a.Dimension == dimension && a.Key == key);
            if (aggregate is null)
            {
                aggregate = new BehaviourAggregate(tenantId, guestId, dimension, key, signal.OccurredAt);
                db.BehaviourAggregates.Add(aggregate);
                existing.Add(aggregate);
            }

            var (oldScore, oldAt) = (aggregate.Score, aggregate.UpdatedAt);
            aggregate.Add(weight, signal.OccurredAt, settings.HalfLife);
            var before = Decay.ScoreAt(oldScore, oldAt, aggregate.UpdatedAt, settings.HalfLife);
            if (Decay.CrossedUp(before, aggregate.Score, settings.Threshold))
            {
                crossed = true;
                telemetry.ThresholdCrossed(SnakeCaseEnumConverter<AffinityDimension>.ToDatabase(dimension));
            }
        }

        return crossed;
    }

    /// <summary>
    /// The (dimension, key) pairs a signal touches. Product attributes come from the <c>product</c> table where
    /// the product is known, and from the signal's own <c>data</c> otherwise.
    /// </summary>
    private static async Task<List<(AffinityDimension Dimension, string Key)>> DimensionKeysAsync(
        MemorithDbContext db, SignalPayload payload, IReadOnlyList<decimal> priceBands, CancellationToken cancellationToken)
    {
        var keys = new HashSet<(AffinityDimension, string)>();
        void Add(AffinityDimension dimension, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                keys.Add((dimension, BehaviourAggregate.NormalizeKey(dimension, value)));
            }
        }

        var skus = payload.Products.Select(p => p.Sku).Distinct(StringComparer.Ordinal).ToList();
        var rows = skus.Count == 0
            ? []
            : await db.Products
                .Where(p => skus.Contains(p.Sku))
                .Select(p => new KnownProduct(p.Sku, p.Brand, p.Categories, p.Price, p.SalePrice))
                .ToListAsync(cancellationToken).ConfigureAwait(false);
        var known = rows.ToDictionary(p => p.Sku, StringComparer.Ordinal);

        foreach (var product in payload.Products)
        {
            known.TryGetValue(product.Sku, out var row);
            Add(AffinityDimension.Product, product.Sku);
            Add(AffinityDimension.Brand, row?.Brand ?? product.Brand);
            foreach (var category in row?.Categories is { Length: > 0 } stored ? stored : product.Categories)
            {
                Add(AffinityDimension.Category, category);
            }

            if ((row?.SalePrice ?? row?.Price ?? product.Price) is { } price && price >= 0)
            {
                Add(AffinityDimension.PriceBand, PriceBands.For(price, priceBands));
            }
        }

        foreach (var brand in payload.Brands)
        {
            Add(AffinityDimension.Brand, brand);
        }

        foreach (var category in payload.Categories)
        {
            Add(AffinityDimension.Category, category);
        }

        return [.. keys];
    }

    /// <summary>
    /// Closes a batch: hands it to extraction (<see cref="ExtractionBatchReady"/>), or, in
    /// <see cref="ExtractionMode.OnReturn"/> for an anonymous, non-purchasing guest, parks it and defers its signals.
    /// </summary>
    private async Task CloseAsync(
        MemorithDbContext db,
        ExtractionBatch batch,
        BatchCloseReason reason,
        DateTimeOffset now,
        bool forceEager,
        GuestActivity? state,
        List<object> outgoing,
        CancellationToken cancellationToken)
    {
        var park = !forceEager && await ShouldParkAsync(db, batch.GuestId, state, cancellationToken).ConfigureAwait(false);
        batch.Close(reason, now, park);
        if (park)
        {
            var ids = batch.SignalIds.ToArray();
            await db.Database.ExecuteSqlAsync(
                $"UPDATE signal SET extraction_state = {Deferred} WHERE tenant_id = {batch.TenantId} AND id = ANY({ids}) AND extraction_state = {Pending}",
                cancellationToken).ConfigureAwait(false);
        }
        else
        {
            outgoing.Add(new ExtractionBatchReady(batch.TenantId, batch.GuestId, batch.Id, [.. batch.SignalIds], now));
        }

        // Saved now, so a new open batch for the guest can follow in the same transaction (one open batch per guest).
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        telemetry.BatchClosed(ReasonTag(reason), park ? "parked" : "ready");
        LogBatchClosed(logger, batch.Id, batch.GuestId, ReasonTag(reason), park ? "parked" : "ready");
    }

    private async Task<bool> ShouldParkAsync(MemorithDbContext db, Guid guestId, GuestActivity? state, CancellationToken cancellationToken)
    {
        if (extraction.Value.Mode != ExtractionMode.OnReturn || state?.HasOrdered == true)
        {
            return false;
        }

        return !await IsKnownAsync(db, guestId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A guest is known once it has an identity from a configured provider (anything but the anonymous built-in kinds).</summary>
    private static Task<bool> IsKnownAsync(MemorithDbContext db, Guid guestId, CancellationToken cancellationToken)
    {
        var browserId = IdentityKind.BrowserId;
        var cdpGuestRef = IdentityKind.CdpGuestRef;
        return db.IdentityLinks.AnyAsync(l => l.GuestId == guestId && l.Kind != browserId && l.Kind != cdpGuestRef, cancellationToken);
    }

    /// <summary>Releases the guest's parked batches to extraction: their signals go back to <c>pending</c>.</summary>
    private async Task ReleaseParkedAsync(
        MemorithDbContext db, Guid tenantId, Guid guestId, string trigger, DateTimeOffset now, List<object> outgoing, CancellationToken cancellationToken)
    {
        var parked = await db.ExtractionBatches.AsTracking()
            .Where(b => b.GuestId == guestId && b.Status == ExtractionBatchStatus.Parked)
            .OrderBy(b => b.OpenedAt)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var batch in parked)
        {
            batch.Release(now);
            var ids = batch.SignalIds.ToArray();
            await db.Database.ExecuteSqlAsync(
                $"UPDATE signal SET extraction_state = {Pending} WHERE tenant_id = {tenantId} AND id = ANY({ids}) AND extraction_state = {Deferred}",
                cancellationToken).ConfigureAwait(false);
            outgoing.Add(new ExtractionBatchReady(tenantId, guestId, batch.Id, [.. batch.SignalIds], now));
            telemetry.BatchReleased(trigger);
        }
    }

    private async Task CloseMovedBatchesAsync(
        MemorithDbContext db, IReadOnlyList<ExtractionBatch> openBatches, Guid targetId, DateTimeOffset now, List<object> outgoing, CancellationToken cancellationToken)
    {
        if (openBatches.Count == 0)
        {
            return;
        }

        var state = await db.GuestActivities.FirstOrDefaultAsync(a => a.GuestId == targetId, cancellationToken).ConfigureAwait(false);
        foreach (var batch in openBatches)
        {
            // Moved and closed in one update, so it never meets the target's own open batch as a second open one.
            batch.MoveTo(targetId);
            await CloseAsync(db, batch, BatchCloseReason.Merge, now, forceEager: false, state, outgoing, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<MergeResult> MergeAsync(
        MemorithDbContext db, Guid tenantId, Guid sourceId, Guid targetId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var links = await db.Database.ExecuteSqlAsync(
            $"UPDATE identity_link SET guest_id = {targetId} WHERE tenant_id = {tenantId} AND guest_id = {sourceId}",
            cancellationToken).ConfigureAwait(false);
        var signals = await db.Database.ExecuteSqlAsync(
            $"UPDATE signal SET guest_id = {targetId} WHERE tenant_id = {tenantId} AND guest_id = {sourceId}",
            cancellationToken).ConfigureAwait(false);

        // Behaviour scores are summed per dimension and key, each decayed to the later of the two times.
        var sourceAggregates = await db.BehaviourAggregates.AsTracking().Where(a => a.GuestId == sourceId)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        if (sourceAggregates.Count > 0)
        {
            var keys = sourceAggregates.Select(a => a.Key).Distinct(StringComparer.Ordinal).ToList();
            var targetAggregates = await db.BehaviourAggregates.AsTracking()
                .Where(a => a.GuestId == targetId && keys.Contains(a.Key))
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var source in sourceAggregates)
            {
                var target = targetAggregates.FirstOrDefault(a => a.Dimension == source.Dimension && a.Key == source.Key);
                if (target is null)
                {
                    target = new BehaviourAggregate(tenantId, targetId, source.Dimension, source.Key, source.UpdatedAt);
                    db.BehaviourAggregates.Add(target);
                }

                target.MergeFrom(source, Options.Aggregates.For(source.Dimension).HalfLife);
                db.BehaviourAggregates.Remove(source);
            }
        }

        var sourceState = await db.GuestActivities.AsTracking().FirstOrDefaultAsync(a => a.GuestId == sourceId, cancellationToken).ConfigureAwait(false);
        if (sourceState is not null)
        {
            var targetState = await db.GuestActivities.AsTracking().FirstOrDefaultAsync(a => a.GuestId == targetId, cancellationToken).ConfigureAwait(false);
            if (targetState is null)
            {
                targetState = new GuestActivity(tenantId, targetId);
                db.GuestActivities.Add(targetState);
            }

            targetState.MergeFrom(sourceState);
            db.GuestActivities.Remove(sourceState);
        }

        // Batches follow their signals. Open ones are closed by the caller; parked ones are released with the target's.
        var batches = await db.ExtractionBatches.AsTracking().Where(b => b.GuestId == sourceId)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var open = new List<ExtractionBatch>();
        var ready = new List<ExtractionBatch>();
        foreach (var batch in batches)
        {
            if (batch.Status == ExtractionBatchStatus.Open)
            {
                // Closed before it moves, so the target's own open batch never conflicts with it.
                open.Add(batch);
                continue;
            }

            batch.MoveTo(targetId);
            if (batch.Status == ExtractionBatchStatus.Ready)
            {
                ready.Add(batch);
            }
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        LogMerged(logger, sourceId, targetId, signals, sourceAggregates.Count);
        return new MergeResult(links, signals, sourceAggregates.Count, sourceState is not null || batches.Count > 0, open, ready);
    }

    /// <summary>
    /// Carries the source guest's active facts over to the target through <see cref="FactWriteCycle"/>, oldest
    /// first, and moves the source's whole fact history (every <c>memory_fact</c> and <c>fact_audit</c> row) to the
    /// target. Each carried fact is a candidate that keeps its type, subject, predicate, value, text, confidence,
    /// expiry, who it is about, its source and its evidence (the signals of its audit rows, which moved with the
    /// signals); the rules decide ADD / UPDATE / DELETE / no change against the target's facts, and the newer
    /// statement wins (<see cref="FactDecisionRules.KeepNewer"/>). No model is called: an ambiguous case is added.
    /// The source's fact is then superseded by the fact that now holds it on the target, with an audit row, so every
    /// carried fact has a trail from the source's history to the target's active fact.
    /// </summary>
    private async Task<FactCarryOver> CarryFactsOverAsync(
        MemorithDbContext db, Guid tenantId, Guid sourceId, Guid targetId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // Locked, so the expiry job (which skips locked rows) leaves them alone. No write cycle can start on the source
        // any more: merged_into is set, and the guest lock refuses a merged guest.
        var carried = await db.MemoryFacts
            .FromSql($"SELECT * FROM memory_fact WHERE tenant_id = {tenantId} AND guest_id = {sourceId} AND status = {ActiveFact} FOR UPDATE")
            .IgnoreQueryFilters([MemorithDbContext.TenantFilter])
            .AsTracking()
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        IReadOnlyList<Guid> changed = [];
        if (carried.Count > 0)
        {
            carried = [.. carried.OrderBy(f => f.UpdatedAt).ThenBy(f => f.Id)];
            var result = await ApplyCarriedAsync(db, tenantId, targetId, carried, now, cancellationToken).ConfigureAwait(false);
            if (result is null)
            {
                // The target stopped being active (erasure); the facts stay with the source.
                LogMergeSkipped(logger, sourceId, targetId, "the target guest is not active; facts not carried over");
                return new FactCarryOver(0, 0, []);
            }

            changed = result.ChangedFactIds;
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        // The history moves with the guest, so the target holds every fact and audit row of the person (erasure
        // finds them by guest id). Moved after the save, so the rows written above move too.
        var history = await db.Database.ExecuteSqlAsync(
            $"UPDATE memory_fact SET guest_id = {targetId} WHERE tenant_id = {tenantId} AND guest_id = {sourceId}",
            cancellationToken).ConfigureAwait(false);
        await db.Database.ExecuteSqlAsync(
            $"UPDATE fact_audit SET guest_id = {targetId} WHERE tenant_id = {tenantId} AND guest_id = {sourceId}",
            cancellationToken).ConfigureAwait(false);
        return new FactCarryOver(carried.Count, history, changed);
    }

    private async Task<WriteCycleResult?> ApplyCarriedAsync(
        MemorithDbContext db, Guid tenantId, Guid targetId, List<MemoryFact> carried, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var ids = carried.Select(f => f.Id).ToList();
        var audits = await db.FactAudits.AsNoTracking().Where(a => ids.Contains(a.FactId))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var evidence = audits.GroupBy(a => a.FactId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<Guid>)[.. g.SelectMany(a => a.SignalIds).Distinct()]);

        var settings = extraction.Value;
        var plan = new List<PlannedFact>(carried.Count);
        foreach (var fact in carried)
        {
            var candidate = FactCandidate.Create(
                    fact.Type, fact.Subject, fact.Predicate, fact.Value, fact.Text, fact.Confidence, fact.ExpiresAt,
                    retracts: false, evidence.GetValueOrDefault(fact.Id))
                .WithAbout(fact.About, fact.AboutRelation);
            var embedding = fact.Embedding ?? ReadOnlyMemory<float>.Empty;
            var similar = embedding.IsEmpty
                ? []
                : await FactSearch.SearchAsync(db, tenantId, targetId, embedding, Math.Max(1, settings.SimilarFacts), settings.AmbiguousSimilarity, cancellationToken)
                    .ConfigureAwait(false);
            plan.Add(new PlannedFact(candidate, embedding, [.. similar.Select(h => new SimilarFactRef(h.Fact.Id, h.Score))], FactActors.IdentityMerge)
            {
                CarriedOver = new CarriedOverFact(fact.Source, fact.UpdatedAt),
            });
        }

        // Each planned fact keeps its own source (CarriedOver); the argument is only the default.
        var thresholds = new FactSimilarityThresholds(settings.DuplicateSimilarity, settings.AmbiguousSimilarity);
        var result = await writeCycle.ApplyAsync(db, tenantId, targetId, plan, FactSource.Extraction, thresholds, now, cancellationToken)
            .ConfigureAwait(false);
        if (result is null)
        {
            return null;
        }

        for (var i = 0; i < carried.Count; i++)
        {
            var fact = carried[i];
            var applied = result.Applied[i];
            var before = fact.ToSnapshotJson();
            var signals = plan[i].Candidate.SignalIds;
            if ((applied.Added ?? applied.Target) is { } holder)
            {
                fact.Supersede(holder.Id, now);
                db.FactAudits.Add(FactAudit.For(fact, FactAuditAction.Update, before, FactActors.IdentityMerge, signals, now));
            }
            else
            {
                // Not expected (a carried fact is never a retraction, so it is always added or matched); it must
                // not stay active on a merged guest either way.
                fact.Erase(now);
                db.FactAudits.Add(FactAudit.For(fact, FactAuditAction.Delete, before, FactActors.IdentityMerge, signals, now));
            }

            telemetry.MergedFact(applied.Reason == FactDecisionRules.OlderEvidence ? "kept_newer" : FactActionTag(applied.Action));
        }

        return result;
    }

    /// <summary>
    /// Folds the source guest's consent decisions into the target's, one row per purpose: the later decision wins
    /// (<see cref="Consent.Record"/>), since both guests are now the same person. The source's rows are removed.
    /// </summary>
    private static async Task<int> FoldConsentAsync(MemorithDbContext db, Guid tenantId, Guid sourceId, Guid targetId, CancellationToken cancellationToken)
    {
        var source = await db.Consents.AsTracking().Where(c => c.GuestId == sourceId).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (source.Count == 0)
        {
            return 0;
        }

        var target = await db.Consents.AsTracking().Where(c => c.GuestId == targetId).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var decision in source)
        {
            if (target.FirstOrDefault(c => c.Purpose == decision.Purpose) is { } current)
            {
                current.Record(decision.Granted, decision.Source, decision.At);
            }
            else
            {
                db.Consents.Add(new Consent(Guid.CreateVersion7(decision.At), tenantId, targetId, decision.Purpose, decision.Granted, decision.Source, decision.At));
            }

            db.Consents.Remove(decision);
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return source.Count;
    }

    /// <summary>
    /// Hands the moved <c>ready</c> batches that still have pending signals to extraction in the target's partition.
    /// Their <see cref="ExtractionBatchReady"/> may have been handled for the source after it was merged, which
    /// leaves the signals pending (<c>guest_merged</c>); a batch already extracted has none and is skipped, and a
    /// second delivery finds nothing pending.
    /// </summary>
    private static async Task HandOverReadyBatchesAsync(
        MemorithDbContext db, IReadOnlyList<ExtractionBatch> ready, Guid targetId, DateTimeOffset now, List<object> outgoing, CancellationToken cancellationToken)
    {
        foreach (var batch in ready)
        {
            var ids = batch.SignalIds.ToList();
            if (await db.Signals.AnyAsync(s => ids.Contains(s.Id) && s.ExtractionState == ExtractionState.Pending, cancellationToken).ConfigureAwait(false))
            {
                outgoing.Add(new ExtractionBatchReady(batch.TenantId, targetId, batch.Id, ids, now));
            }
        }
    }

    private static string FactActionTag(FactAction action) => action switch
    {
        FactAction.Add => "add",
        FactAction.Update => "update",
        FactAction.Delete => "delete",
        _ => "none",
    };

    private static Activity? StartActivity(string name, Guid tenantId, Guid guestId)
    {
        var activity = IngestionTelemetry.ActivitySource.StartActivity(name);
        activity?.SetTag("memorith.tenant_id", tenantId);
        activity?.SetTag("memorith.guest_id", guestId);
        return activity;
    }

    private static string KindTag(SignalKind kind) => SnakeCaseEnumConverter<SignalKind>.ToDatabase(kind);

    private static string ReasonTag(BatchCloseReason reason) => SnakeCaseEnumConverter<BatchCloseReason>.ToDatabase(reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Signal {SignalId} not found; skipped")]
    private static partial void LogSignalMissing(ILogger logger, Guid signalId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Signal {SignalId} does not belong to guest {GuestId} or a guest merged into it; skipped")]
    private static partial void LogSignalMismatch(ILogger logger, Guid signalId, Guid guestId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Merging guest {SourceGuestId} into {TargetGuestId} (shared identity)")]
    private static partial void LogMerging(ILogger logger, Guid sourceGuestId, Guid targetGuestId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Merged guest {SourceGuestId} into {TargetGuestId}: {Signals} signals, {Aggregates} behaviour scores moved")]
    private static partial void LogMerged(ILogger logger, Guid sourceGuestId, Guid targetGuestId, int signals, int aggregates);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Merge of guest {SourceGuestId} into {TargetGuestId} skipped: {Reason}")]
    private static partial void LogMergeSkipped(ILogger logger, Guid sourceGuestId, Guid targetGuestId, string reason);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Extraction batch {BatchId} of guest {GuestId} closed ({Reason}): {Outcome}")]
    private static partial void LogBatchClosed(ILogger logger, Guid batchId, Guid guestId, string reason, string outcome);

    private sealed record KnownProduct(string Sku, string? Brand, string[]? Categories, decimal? Price, decimal? SalePrice);

    private sealed record MergeTarget(Guid GuestId, Guid LinkId, IdentityKind Kind);

    private sealed record IdentityOutcome(bool NewKnownIdentity, MergeTarget? MergeInto);

    private sealed record MergeResult(
        int Links, int Signals, int Aggregates, bool OtherState, IReadOnlyList<ExtractionBatch> OpenBatches, IReadOnlyList<ExtractionBatch> ReadyBatches)
    {
        public bool Any => Links > 0 || Signals > 0 || Aggregates > 0 || OtherState || OpenBatches.Count > 0;
    }

    /// <param name="Carried">Active facts carried over through the write cycle.</param>
    /// <param name="History">Fact rows moved to the target (the carried ones and the source's history).</param>
    /// <param name="Changed">Facts of the target the write cycle created or changed.</param>
    private sealed record FactCarryOver(int Carried, int History, IReadOnlyList<Guid> Changed)
    {
        public bool Any => Carried > 0 || History > 0;
    }
}
