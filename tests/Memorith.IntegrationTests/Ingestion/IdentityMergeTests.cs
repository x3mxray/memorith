using System.Text.Json;
using Memorith.Core.Guests;
using Memorith.Core.Ingestion;
using Memorith.Core.Memory;
using Memorith.Core.Messages;
using Memorith.Core.Signals;
using Memorith.Core.Verticals;
using Memorith.Infrastructure.Memory;
using Memorith.IntegrationTests.Persistence;
using Memorith.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Memorith.IntegrationTests.Ingestion;

/// <summary>
/// T4.5: the identity merge (architecture §6.4). An anonymous guest (the phone) logs in with the membership id a
/// known guest (the laptop) already holds; its facts are carried over through the write cycle, its consent folded in
/// and its pending text handed to extraction. Travel pack, as in the demo's act 5.
/// </summary>
public class IdentityMergeTests(PostgresFixture postgres)
{
    private static readonly IdentityKind Membership = new("membershipId");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_merge_carries_facts_over_and_the_newer_statement_wins()
    {
        await using var host = await IngestionTestHost.StartAsync(postgres, Settings());
        var tenantId = await host.SeedTenantAsync("merge-facts");
        var known = await host.SeedGuestAsync(tenantId, (Membership, "SW-1042"));
        var anonymous = await host.SeedGuestAsync(tenantId);
        var now = WholeSeconds(DateTimeOffset.UtcNow);

        // What the laptop (known) and the phone (anonymous) learned, and when.
        var couple = await SeedFactAsync(host, tenantId, known, "travel_party", "is", "couple", now.AddDays(-10));
        var layover = await SeedFactAsync(host, tenantId, known, "max_layover", "is", "2 hours", now.AddDays(-1));
        var beach = await SeedFactAsync(host, tenantId, known, "destination_type", "prefers", "beach", now.AddDays(-5), confidence: 0.7);
        var family = await SeedFactAsync(host, tenantId, anonymous, "travel_party", "is", "family 2+2", now.AddDays(-2));
        var oldLayover = await SeedFactAsync(host, tenantId, anonymous, "max_layover", "is", "4 hours", now.AddDays(-3));
        var beachAgain = await SeedFactAsync(host, tenantId, anonymous, "destination_type", "prefers", "beach", now.AddDays(-4), confidence: 0.95);
        var husband = await SeedFactAsync(host, tenantId, anonymous, "diet", "is", "vegetarian", now.AddDays(-2), FactAbout.Companion, "husband");

        var login = await host.SendAsync(tenantId, anonymous, SignalKind.Identity, identifiers: [("membershipId", "SW-1042")]);
        var change = await host.Probe.WaitForAsync<MemoryChanged>(m => m.GuestId == known && m.Source == MemoryChangeSource.Merge, "MemoryChanged for the merge");
        await host.WaitProcessedAsync(tenantId, login);

        var facts = await host.QueryAsync(tenantId, db => db.MemoryFacts.Where(f => f.GuestId == known || f.GuestId == anonymous).ToListAsync(Ct));
        facts.ShouldAllBe(f => f.GuestId == known, "the merged guest's fact history moves with it");
        facts.Count.ShouldBe(9, "7 seeded, plus the carried party and diet");
        var active = facts.Where(f => f.Status == FactStatus.Active).ToList();
        active.Select(f => f.Subject).ShouldBe(["travel_party", "max_layover", "destination_type", "diet"], ignoreOrder: true);

        // Stated later on the phone: it replaces the laptop's, keeps its source and holds from when it was stated.
        var party = active.Single(f => f.Subject == "travel_party");
        FactDecisionRules.SameValue(party.Value, Json("family 2+2")).ShouldBeTrue(party.Value);
        party.Source.ShouldBe(FactSource.Extraction);
        party.ValidFrom.ShouldBe(family.Fact.UpdatedAt);
        var replaced = facts.Single(f => f.Id == couple.Fact.Id);
        replaced.Status.ShouldBe(FactStatus.Superseded);
        replaced.SupersededBy.ShouldBe(party.Id);
        facts.Single(f => f.Id == family.Fact.Id).SupersededBy.ShouldBe(party.Id, "the phone's own row points to the fact that now holds it");

        // Stated later on the laptop: the laptop's stays, the phone's older one becomes history.
        active.Single(f => f.Subject == "max_layover").Id.ShouldBe(layover.Fact.Id);
        var older = facts.Single(f => f.Id == oldLayover.Fact.Id);
        older.Status.ShouldBe(FactStatus.Superseded);
        older.SupersededBy.ShouldBe(layover.Fact.Id);

        // Known on both: one fact, reinforced by the stronger statement.
        var destination = active.Single(f => f.Subject == "destination_type");
        destination.Id.ShouldBe(beach.Fact.Id);
        destination.Confidence.ShouldBe(0.95);
        facts.Single(f => f.Id == beachAgain.Fact.Id).SupersededBy.ShouldBe(beach.Fact.Id);

        // About the husband: new to the known guest, still about the husband.
        var diet = active.Single(f => f.Subject == "diet");
        diet.About.ShouldBe(FactAbout.Companion);
        diet.AboutRelation.ShouldBe("husband");

        // Provenance: the carried fact's ADD names the merge and keeps the phone's evidence; no audit row stays behind.
        var audits = await host.QueryAsync(tenantId, db => db.FactAudits.Where(a => a.GuestId == known || a.GuestId == anonymous).ToListAsync(Ct));
        audits.ShouldAllBe(a => a.GuestId == known);
        var added = audits.Single(a => a.FactId == party.Id && a.Action == FactAuditAction.Add);
        added.Actor.ShouldBe(FactActors.IdentityMerge);
        added.SignalIds.ShouldBe(family.Evidence);
        audits.Single(a => a.FactId == family.Fact.Id && a.Action == FactAuditAction.Update).Actor.ShouldBe(FactActors.IdentityMerge);
        audits.Single(a => a.FactId == husband.Fact.Id && a.Action == FactAuditAction.Update).SignalIds.ShouldBe(husband.Evidence);

        change.FactIds.ShouldBe([party.Id, couple.Fact.Id, destination.Id, diet.Id], ignoreOrder: true);

        // Nothing can be written to the merged guest any more (an extraction that was in flight finds it locked out).
        var cycle = host.Services.GetRequiredService<FactWriteCycle>();
        var candidate = FactCandidate.Create(FactType.Preference, "season", "prefers", Json("winter"), "Prefers winter trips", 0.9);
        var late = await host.InTransactionAsync(tenantId, db => cycle.ApplyAsync(
            db, tenantId, anonymous, [new PlannedFact(candidate, ReadOnlyMemory<float>.Empty, [], "test")], FactSource.Explicit,
            new FactSimilarityThresholds(), DateTimeOffset.UtcNow, Ct));
        late.ShouldBeNull();
    }

    [Fact]
    public async Task A_repeated_merge_changes_nothing()
    {
        await using var host = await IngestionTestHost.StartAsync(postgres, Settings());
        var tenantId = await host.SeedTenantAsync("merge-repeat");
        var known = await host.SeedGuestAsync(tenantId, (Membership, "SW-2001"));
        var anonymous = await host.SeedGuestAsync(tenantId);
        var now = WholeSeconds(DateTimeOffset.UtcNow);
        await SeedFactAsync(host, tenantId, known, "travel_party", "is", "couple", now.AddDays(-3));
        await SeedFactAsync(host, tenantId, anonymous, "travel_party", "is", "family", now.AddDays(-1));
        await SeedFactAsync(host, tenantId, anonymous, "season", "prefers", "winter", now.AddDays(-1));

        var login = await host.SendAsync(tenantId, anonymous, SignalKind.Identity, identifiers: [("membershipId", "SW-2001")]);
        await host.Probe.WaitForAsync<MemoryChanged>(m => m.GuestId == known && m.Source == MemoryChangeSource.Merge, "the first merge");
        await host.WaitProcessedAsync(tenantId, login);
        var before = await StateAsync(host, tenantId, known);

        // The same IdentityLinked again (a redelivery). A later signal in the known guest's partition runs after it.
        var merge = host.Probe.Of<IdentityLinked>().Single(l => l.MergedGuestId == anonymous);
        await host.PublishAsync(tenantId, merge);
        var after = await host.SendAsync(tenantId, known, SignalKind.View);
        await host.WaitProcessedAsync(tenantId, after);

        (await StateAsync(host, tenantId, known)).ShouldBe(before);
        host.Probe.Of<MemoryChanged>().Count(m => m.GuestId == known && m.Source == MemoryChangeSource.Merge).ShouldBe(1);
        (await host.QueryAsync(tenantId, db => db.MemoryFacts.CountAsync(f => f.GuestId == anonymous, Ct))).ShouldBe(0);
    }

    [Fact]
    public async Task A_merge_releases_the_parked_batches_of_the_anonymous_guest()
    {
        await using var host = await IngestionTestHost.StartAsync(postgres, Settings(new()
        {
            ["Extraction:Mode"] = "OnReturn",
            ["Ingestion:Batch:MaxSignals"] = "1",
        }));
        var tenantId = await host.SeedTenantAsync("merge-parked");
        var known = await host.SeedGuestAsync(tenantId, (Membership, "SW-3003"));
        var anonymous = await host.SeedGuestAsync(tenantId);

        // Anonymous and not buying: in OnReturn mode the closed batch is parked and its text deferred.
        var chat = await host.SendAsync(tenantId, anonymous, SignalKind.Chat, text: "we travel with our two kids");
        await host.WaitProcessedAsync(tenantId, chat);
        var parked = await host.QueryAsync(tenantId, db => db.ExtractionBatches.SingleAsync(b => b.GuestId == anonymous, Ct));
        parked.Status.ShouldBe(ExtractionBatchStatus.Parked);
        host.Probe.Of<ExtractionBatchReady>().ShouldBeEmpty();

        var login = await host.SendAsync(tenantId, anonymous, SignalKind.Identity, identifiers: [("membershipId", "SW-3003")]);
        var ready = await host.Probe.WaitForAsync<ExtractionBatchReady>(b => b.BatchId == parked.Id, "the released batch");
        ready.GuestId.ShouldBe(known);
        ready.SignalIds.ShouldBe([chat.SignalId]);
        await host.WaitProcessedAsync(tenantId, login);

        var batch = await host.QueryAsync(tenantId, db => db.ExtractionBatches.SingleAsync(b => b.Id == parked.Id, Ct));
        batch.GuestId.ShouldBe(known);
        batch.Status.ShouldBe(ExtractionBatchStatus.Ready);
        var signal = await host.QueryAsync(tenantId, db => db.Signals.SingleAsync(s => s.Id == chat.SignalId, Ct));
        signal.GuestId.ShouldBe(known);
        signal.ExtractionState.ShouldBe(ExtractionState.Pending);
    }

    [Fact]
    public async Task A_merge_hands_moved_ready_batches_with_pending_text_to_extraction()
    {
        await using var host = await IngestionTestHost.StartAsync(postgres, Settings(new()
        {
            ["Extraction:Mode"] = "Eager",
            ["Ingestion:Batch:MaxSignals"] = "1",
        }));
        var tenantId = await host.SeedTenantAsync("merge-ready");
        var known = await host.SeedGuestAsync(tenantId, (Membership, "SW-4004"));
        var anonymous = await host.SeedGuestAsync(tenantId);

        // Two batches close as ready for the anonymous guest. Their ExtractionBatchReady was taken (the probe stands in for
        // an extraction that found the guest merged), so their text is still pending; the second one was extracted after all.
        var first = await host.SendAsync(tenantId, anonymous, SignalKind.Chat, text: "we want a quiet beach in March");
        var second = await host.SendAsync(tenantId, anonymous, SignalKind.Chat, text: "my husband is vegetarian");
        await host.WaitProcessedAsync(tenantId, first, second);
        var batches = await host.QueryAsync(tenantId, db => db.ExtractionBatches.Where(b => b.GuestId == anonymous).ToListAsync(Ct));
        batches.Count.ShouldBe(2);
        batches.ShouldAllBe(b => b.Status == ExtractionBatchStatus.Ready);
        var pendingBatch = batches.Single(b => b.SignalIds.Contains(first.SignalId));
        await host.InTransactionAsync(tenantId, db => db.Database.ExecuteSqlAsync(
            $"UPDATE signal SET extraction_state = 'extracted' WHERE tenant_id = {tenantId} AND id = {second.SignalId}", Ct));

        var login = await host.SendAsync(tenantId, anonymous, SignalKind.Identity, identifiers: [("membershipId", "SW-4004")]);
        var handed = await host.Probe.WaitForAsync<ExtractionBatchReady>(b => b.GuestId == known, "the handed-over batch");
        await host.WaitProcessedAsync(tenantId, login);

        handed.BatchId.ShouldBe(pendingBatch.Id);
        handed.SignalIds.ShouldBe([first.SignalId]);
        host.Probe.Of<ExtractionBatchReady>().Count(b => b.GuestId == known).ShouldBe(1, "the extracted batch is not handed over");
        (await host.QueryAsync(tenantId, db => db.ExtractionBatches.CountAsync(b => b.GuestId == known, Ct))).ShouldBe(2);
    }

    [Fact]
    public async Task A_merge_folds_consent_in_and_the_later_decision_wins()
    {
        await using var host = await IngestionTestHost.StartAsync(postgres, Settings());
        var tenantId = await host.SeedTenantAsync("merge-consent");
        var known = await host.SeedGuestAsync(tenantId, (Membership, "SW-5005"));
        var anonymous = await host.SeedGuestAsync(tenantId);
        var now = WholeSeconds(DateTimeOffset.UtcNow);
        await host.InTransactionAsync(tenantId, db =>
        {
            db.Consents.Add(new Consent(Guid.CreateVersion7(), tenantId, known, ConsentPurpose.Profiling, granted: true, "laptop", now.AddDays(-1)));
            db.Consents.Add(new Consent(Guid.CreateVersion7(), tenantId, anonymous, ConsentPurpose.Profiling, granted: false, "phone", now.AddHours(-1)));
            db.Consents.Add(new Consent(Guid.CreateVersion7(), tenantId, anonymous, ConsentPurpose.Personalization, granted: true, "phone", now.AddHours(-2)));
            return Task.FromResult(0);
        });

        var login = await host.SendAsync(tenantId, anonymous, SignalKind.Identity, identifiers: [("membershipId", "SW-5005")]);
        await host.Probe.WaitForAsync<MemoryChanged>(m => m.GuestId == known && m.Source == MemoryChangeSource.Merge, "the merge");
        await host.WaitProcessedAsync(tenantId, login);

        var consents = await host.QueryAsync(tenantId, db => db.Consents.Where(c => c.GuestId == known || c.GuestId == anonymous).ToListAsync(Ct));
        consents.ShouldAllBe(c => c.GuestId == known);
        var profiling = consents.Single(c => c.Purpose == ConsentPurpose.Profiling);
        profiling.Granted.ShouldBeFalse("the phone's refusal is the later decision");
        profiling.Source.ShouldBe("phone");
        consents.Single(c => c.Purpose == ConsentPurpose.Personalization).Granted.ShouldBeTrue();
    }

    private static Dictionary<string, string?> Settings(Dictionary<string, string?>? extra = null)
    {
        var settings = new Dictionary<string, string?> { ["Vertical:Pack"] = "travel" };
        foreach (var (key, value) in extra ?? new Dictionary<string, string?>())
        {
            settings[key] = value;
        }

        return settings;
    }

    /// <summary>
    /// An active fact as the write cycle stores it (embedded, with its ADD audit row and one evidence signal), stated at
    /// <paramref name="at"/>.
    /// </summary>
    private static async Task<SeededFact> SeedFactAsync(
        IngestionTestHost host, Guid tenantId, Guid guestId, string subject, string predicate, string value, DateTimeOffset at,
        FactAbout about = FactAbout.Self, string? relation = null, double confidence = 0.8)
    {
        var text = $"{subject} {predicate} {value}" + (relation is null ? string.Empty : $" ({relation})");
        var fact = MemoryFact.CreateCandidate(
            Guid.CreateVersion7(at), tenantId, guestId, FactType.Preference, subject, predicate, Json(value), text, confidence, FactSource.Extraction, at);
        fact.SetAbout(about, relation);
        fact.SetEmbedding(FakeEmbeddingGenerator.Vector(text, MemoryFact.EmbeddingDimensions), at);
        fact.Validate(at);
        fact.Activate(at);
        Guid[] evidence = [Guid.CreateVersion7(at)];
        await host.InTransactionAsync(tenantId, db =>
        {
            db.MemoryFacts.Add(fact);
            db.FactAudits.Add(FactAudit.For(fact, FactAuditAction.Add, before: null, "fake/extraction.v3+travel.v1", evidence, at));
            return Task.FromResult(0);
        });
        return new SeededFact(fact, evidence);
    }

    /// <summary>Everything a merge could change for <paramref name="guestId"/>, as comparable text.</summary>
    private static Task<string> StateAsync(IngestionTestHost host, Guid tenantId, Guid guestId) =>
        host.QueryAsync(tenantId, async db =>
        {
            var facts = await db.MemoryFacts.Where(f => f.GuestId == guestId).OrderBy(f => f.Id)
                .Select(f => new { f.Id, f.Status, f.Confidence, f.SupersededBy }).ToListAsync(Ct);
            var audits = await db.FactAudits.CountAsync(a => a.GuestId == guestId, Ct);
            var links = await db.IdentityLinks.CountAsync(l => l.GuestId == guestId, Ct);
            var consents = await db.Consents.CountAsync(c => c.GuestId == guestId, Ct);
            return JsonSerializer.Serialize(new { facts, audits, links, consents });
        });

    private static DateTimeOffset WholeSeconds(DateTimeOffset at) => at.AddTicks(-(at.Ticks % TimeSpan.TicksPerSecond));

    private static string Json(string value) => JsonSerializer.Serialize(value);

    private sealed record SeededFact(MemoryFact Fact, Guid[] Evidence);
}
