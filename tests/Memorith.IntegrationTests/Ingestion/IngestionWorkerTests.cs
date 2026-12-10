using System.Text.Json.Nodes;
using Memorith.Core.Behaviour;
using Memorith.Core.Catalog;
using Memorith.Core.Guests;
using Memorith.Core.Ingestion;
using Memorith.Core.Messages;
using Memorith.Core.Signals;
using Memorith.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace Memorith.IntegrationTests.Ingestion;

public class IngestionWorkerTests(PostgresFixture postgres)
{
    private static readonly IdentityKind Email = new("email");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_batch_closes_after_max_signals()
    {
        await using var host = await IngestionTestHost.StartAsync(postgres, new Dictionary<string, string?> { ["Ingestion:Batch:MaxSignals"] = "3" });
        var tenantId = await host.SeedTenantAsync("max-signals");
        var guestId = await host.SeedGuestAsync(tenantId);

        var chats = new List<SignalReceived>();
        for (var i = 0; i < 3; i++)
        {
            chats.Add(await host.SendAsync(tenantId, guestId, SignalKind.Chat, text: $"message {i}"));
        }

        var ready = await host.Probe.WaitForAsync<ExtractionBatchReady>(b => b.GuestId == guestId, "the full batch");
        ready.SignalIds.ShouldBe(chats.Select(c => c.SignalId));
        ready.TenantId.ShouldBe(tenantId);

        var batch = await host.QueryAsync(tenantId, db => db.ExtractionBatches.SingleAsync(b => b.Id == ready.BatchId, Ct));
        batch.Status.ShouldBe(ExtractionBatchStatus.Ready);
        batch.CloseReason.ShouldBe(BatchCloseReason.MaxSignals);

        // One session: the three chats arrived well within the inactivity gap.
        host.Probe.Of<SessionStarted>().Count(s => s.GuestId == guestId).ShouldBe(1);
        var states = await host.QueryAsync(tenantId, db => db.Signals.Where(s => s.GuestId == guestId).Select(s => s.ExtractionState).ToListAsync(Ct));
        states.ShouldAllBe(s => s == ExtractionState.Pending, "ready signals wait for the Extraction Worker");
    }

    [Fact]
    public async Task The_batch_closes_after_max_age()
    {
        await using var host = await IngestionTestHost.StartAsync(postgres, new Dictionary<string, string?>
        {
            ["Ingestion:Batch:MaxAge"] = "00:00:02",
        });
        var tenantId = await host.SeedTenantAsync("max-age");
        var guestId = await host.SeedGuestAsync(tenantId);

        var chat = await host.SendAsync(tenantId, guestId, SignalKind.Chat, text: "looking for running shoes");
        await host.WaitProcessedAsync(tenantId, chat);

        // Activity keeps the session open, so only the age can close the batch.
        var view = await host.SendAsync(tenantId, guestId, SignalKind.View, data: new JsonObject { ["productId"] = "sku-1" });

        var ready = await host.Probe.WaitForAsync<ExtractionBatchReady>(b => b.GuestId == guestId, "the batch to close by age");
        ready.SignalIds.ShouldBe([chat.SignalId]);
        var batch = await host.QueryAsync(tenantId, db => db.ExtractionBatches.SingleAsync(b => b.Id == ready.BatchId, Ct));
        batch.CloseReason.ShouldBe(BatchCloseReason.MaxAge);
        await host.WaitProcessedAsync(tenantId, view);
    }

    [Fact]
    public async Task The_batch_closes_when_the_session_ends_by_inactivity()
    {
        await using var host = await IngestionTestHost.StartAsync(postgres, new Dictionary<string, string?>
        {
            ["Ingestion:SessionInactivityGap"] = "00:00:02",
        });
        var tenantId = await host.SeedTenantAsync("session-timeout");
        var guestId = await host.SeedGuestAsync(tenantId);

        var chat = await host.SendAsync(tenantId, guestId, SignalKind.Chat, text: "is this jacket waterproof?");

        var ready = await host.Probe.WaitForAsync<ExtractionBatchReady>(b => b.GuestId == guestId, "the batch to close at session end");
        ready.SignalIds.ShouldBe([chat.SignalId]);
        var batch = await host.QueryAsync(tenantId, db => db.ExtractionBatches.SingleAsync(b => b.Id == ready.BatchId, Ct));
        batch.CloseReason.ShouldBe(BatchCloseReason.SessionEnd);
    }

    [Fact]
    public async Task A_new_session_closes_the_previous_sessions_batch_and_publishes_SessionStarted()
    {
        await using var host = await IngestionTestHost.StartAsync(postgres);
        var tenantId = await host.SeedTenantAsync("session-new");
        var guestId = await host.SeedGuestAsync(tenantId);
        var earlier = DateTimeOffset.UtcNow.AddHours(-3);

        var chat = await host.SendAsync(tenantId, guestId, SignalKind.Chat, occurredAt: earlier, text: "I need a gift for my dad", sessionId: "s-1");
        var late = await host.SendAsync(tenantId, guestId, SignalKind.View, occurredAt: earlier.AddMinutes(5), sessionId: "s-1");
        var next = await host.SendAsync(tenantId, guestId, SignalKind.View, data: new JsonObject { ["productId"] = "sku-1" }, sessionId: "s-2");

        var ready = await host.Probe.WaitForAsync<ExtractionBatchReady>(b => b.GuestId == guestId, "the previous session's batch");
        ready.SignalIds.ShouldBe([chat.SignalId]);
        await host.WaitProcessedAsync(tenantId, chat, late, next);

        var sessions = host.Probe.Of<SessionStarted>().Where(s => s.GuestId == guestId).ToList();
        sessions.Count.ShouldBe(2, "s-1 and s-2");
        sessions.Select(s => s.SessionId).ShouldBeUnique();
        sessions.ShouldAllBe(s => s.SessionId != "s-1" && s.SessionId != "s-2", "messages carry Memorith's session id, never the site's");
        (sessions[0].StartedAt - chat.OccurredAt).Duration().ShouldBeLessThan(TimeSpan.FromMilliseconds(1), "Postgres keeps microseconds");
        var batch = await host.QueryAsync(tenantId, db => db.ExtractionBatches.SingleAsync(b => b.Id == ready.BatchId, Ct));
        batch.CloseReason.ShouldBe(BatchCloseReason.SessionEnd);

        var state = await host.QueryAsync(tenantId, db => db.GuestActivities.SingleAsync(a => a.GuestId == guestId, Ct));
        state.SessionCount.ShouldBe(2);
        (state.SessionId, state.ExternalSessionId).ShouldBe((sessions[1].SessionId, "s-2"));
    }

    [Fact]
    public async Task OnReturn_parks_an_anonymous_guests_batch_until_the_guest_identifies()
    {
        await using var host = await IngestionTestHost.StartAsync(postgres, new Dictionary<string, string?>
        {
            ["Extraction:Mode"] = "OnReturn",
            ["Ingestion:Batch:MaxSignals"] = "2",
        });
        var tenantId = await host.SeedTenantAsync("on-return-identity");
        var guestId = await host.SeedGuestAsync(tenantId);

        var first = await host.SendAsync(tenantId, guestId, SignalKind.Chat, text: "do you have this in size 43?");
        var second = await host.SendAsync(tenantId, guestId, SignalKind.Review, text: "great fit, a bit narrow");
        await host.WaitProcessedAsync(tenantId, first, second);

        var parked = await host.QueryAsync(tenantId, db => db.ExtractionBatches.SingleAsync(b => b.GuestId == guestId, Ct));
        parked.Status.ShouldBe(ExtractionBatchStatus.Parked);
        parked.CloseReason.ShouldBe(BatchCloseReason.MaxSignals);
        (await ExtractionStatesAsync(host, tenantId, first, second)).ShouldAllBe(s => s == ExtractionState.Deferred);
        host.Probe.Of<ExtractionBatchReady>().ShouldBeEmpty("an anonymous, non-purchasing guest's text is held back");

        var email = EmailHash.Compute("shopper@example.com");
        var identity = await host.SendAsync(tenantId, guestId, SignalKind.Identity, emailSha256: email);

        var ready = await host.Probe.WaitForAsync<ExtractionBatchReady>(b => b.GuestId == guestId, "the released batch");
        ready.BatchId.ShouldBe(parked.Id);
        ready.SignalIds.ShouldBe([first.SignalId, second.SignalId]);
        await host.WaitProcessedAsync(tenantId, identity);
        (await ExtractionStatesAsync(host, tenantId, first, second)).ShouldAllBe(s => s == ExtractionState.Pending);

        var linked = await host.Probe.WaitForAsync<IdentityLinked>(l => l.GuestId == guestId, "the email link");
        linked.Kind.ShouldBe(Email);
        linked.MergedGuestId.ShouldBeNull();
        var links = await host.QueryAsync(tenantId, db => db.IdentityLinks.Where(l => l.GuestId == guestId).Select(l => l.Kind).ToListAsync(Ct));
        links.ShouldBe([IdentityKind.BrowserId, Email], ignoreOrder: true);

        // Known now: later batches go to extraction at once.
        var third = await host.SendAsync(tenantId, guestId, SignalKind.Chat, text: "and in blue?");
        var fourth = await host.SendAsync(tenantId, guestId, SignalKind.Chat, text: "thanks");
        var eager = await host.Probe.WaitForAsync<ExtractionBatchReady>(b => b.GuestId == guestId && b.BatchId != parked.Id, "the next batch, eagerly");
        eager.SignalIds.ShouldBe([third.SignalId, fourth.SignalId]);
    }

    [Fact]
    public async Task OnReturn_releases_parked_batches_on_a_return_visit_and_on_an_order()
    {
        await using var host = await IngestionTestHost.StartAsync(postgres, new Dictionary<string, string?>
        {
            ["Extraction:Mode"] = "OnReturn",
            ["Ingestion:Batch:MaxSignals"] = "1",
        });
        var tenantId = await host.SeedTenantAsync("on-return-visit");
        var returning = await host.SeedGuestAsync(tenantId);
        var buyer = await host.SeedGuestAsync(tenantId);
        var earlier = DateTimeOffset.UtcNow.AddDays(-2);

        // Return visit: a chat two days ago is parked; today's first signal starts a second session and releases it.
        var oldChat = await host.SendAsync(tenantId, returning, SignalKind.Chat, occurredAt: earlier, text: "just browsing");
        await host.WaitProcessedAsync(tenantId, oldChat);
        host.Probe.Of<ExtractionBatchReady>().ShouldBeEmpty();
        await host.SendAsync(tenantId, returning, SignalKind.View, data: new JsonObject { ["productId"] = "sku-1" });
        var released = await host.Probe.WaitForAsync<ExtractionBatchReady>(b => b.GuestId == returning, "release on return");
        released.SignalIds.ShouldBe([oldChat.SignalId]);

        // Order: same session, but buying makes the guest worth extracting.
        var chat = await host.SendAsync(tenantId, buyer, SignalKind.Chat, text: "which one lasts longer?");
        await host.WaitProcessedAsync(tenantId, chat);
        host.Probe.Of<ExtractionBatchReady>().ShouldNotContain(b => b.GuestId == buyer);
        await host.SendAsync(tenantId, buyer, SignalKind.Order, data: new JsonObject
        {
            ["orderId"] = "o-1",
            ["items"] = new JsonArray(new JsonObject { ["productId"] = "sku-9", ["price"] = 80 }),
        });
        var bought = await host.Probe.WaitForAsync<ExtractionBatchReady>(b => b.GuestId == buyer, "release on order");
        bought.SignalIds.ShouldBe([chat.SignalId]);

        // A purchasing guest is extracted eagerly from then on.
        var after = await host.SendAsync(tenantId, buyer, SignalKind.Chat, text: "when will it ship?");
        await host.Probe.WaitForAsync<ExtractionBatchReady>(b => b.GuestId == buyer && b.SignalIds.Contains(after.SignalId), "eager after the order");
    }

    [Fact]
    public async Task Behaviour_signals_update_decayed_scores_from_the_catalog_and_publish_MemoryChanged_on_a_threshold()
    {
        await using var host = await IngestionTestHost.StartAsync(postgres, new Dictionary<string, string?>
        {
            ["Ingestion:Aggregates:Brand:Threshold"] = "3.5",
            ["Ingestion:Aggregates:Brand:HalfLife"] = "10.00:00:00",
            ["Ingestion:Aggregates:PriceBands:0"] = "50",
            ["Ingestion:Aggregates:PriceBands:1"] = "100",
        });
        var tenantId = await host.SeedTenantAsync("aggregates");
        var guestId = await host.SeedGuestAsync(tenantId);
        await host.QueryAsync(tenantId, async db =>
        {
            db.Products.Add(new Product(Guid.CreateVersion7(), tenantId, "json", new ProductData
            {
                Sku = "SKU-1",
                Brand = "Acme",
                Categories = ["Shoes", "Running"],
                Price = 120m,
                SalePrice = 75m,
                ContentHash = new string('a', 64),
            }, DateTimeOffset.UtcNow));
            return await db.SaveChangesAsync(Ct);
        });

        var now = DateTimeOffset.UtcNow;
        var oldView = await host.SendAsync(tenantId, guestId, SignalKind.View, occurredAt: now.AddDays(-10),
            data: new JsonObject { ["productId"] = "SKU-1", ["brand"] = "Ignored, the catalog wins" });
        var view = await host.SendAsync(tenantId, guestId, SignalKind.View, occurredAt: now, data: new JsonObject { ["productId"] = "SKU-1" });
        await host.WaitProcessedAsync(tenantId, oldView, view);
        host.Probe.Of<MemoryChanged>().ShouldBeEmpty("brand score 0.5 + 1 = 1.5 is below the threshold");

        // An unknown product brings its own attributes; a search brings a category.
        var add = await host.SendAsync(tenantId, guestId, SignalKind.Add, occurredAt: now,
            data: new JsonObject { ["productId"] = "SKU-1", ["quantity"] = 1 });
        var other = await host.SendAsync(tenantId, guestId, SignalKind.View, occurredAt: now,
            data: new JsonObject { ["productId"] = "x-42", ["brand"] = "Globex", ["category"] = "Socks", ["price"] = "9.99" });
        var search = await host.SendAsync(tenantId, guestId, SignalKind.Search, occurredAt: now,
            data: new JsonObject { ["query"] = "trail shoes", ["category"] = "Trail" });

        var changed = await host.Probe.WaitForAsync<MemoryChanged>(m => m.GuestId == guestId, "brand affinity crossing its threshold");
        changed.Source.ShouldBe(MemoryChangeSource.Behaviour);
        changed.FactIds.ShouldBeEmpty();
        await host.WaitProcessedAsync(tenantId, add, other, search);
        host.Probe.Of<MemoryChanged>().Count(m => m.GuestId == guestId).ShouldBe(1, "only the crossing publishes");

        var scores = await host.QueryAsync(tenantId, db => db.BehaviourAggregates.Where(a => a.GuestId == guestId).ToListAsync(Ct));
        double Score(AffinityDimension dimension, string key) =>
            scores.Single(a => a.Dimension == dimension && a.Key == key).ScoreAt(now, TimeSpan.FromDays(10));

        Score(AffinityDimension.Brand, "acme").ShouldBe(0.5 + 1 + 3, 1e-6);
        Score(AffinityDimension.Product, "SKU-1").ShouldBeGreaterThan(4);
        Score(AffinityDimension.Category, "running").ShouldBeGreaterThan(4);
        scores.ShouldContain(a => a.Dimension == AffinityDimension.PriceBand && a.Key == "50-100", "the sale price counts");
        scores.ShouldContain(a => a.Dimension == AffinityDimension.Brand && a.Key == "globex");
        scores.ShouldContain(a => a.Dimension == AffinityDimension.PriceBand && a.Key == "0-50");
        scores.ShouldContain(a => a.Dimension == AffinityDimension.Category && a.Key == "trail");
        scores.ShouldNotContain(a => a.Key.Contains("ignored", StringComparison.Ordinal));
        scores.ShouldAllBe(a => a.TenantId == tenantId);
    }

    [Fact]
    public async Task A_redelivered_signal_is_processed_once()
    {
        await using var host = await IngestionTestHost.StartAsync(postgres);
        var tenantId = await host.SeedTenantAsync("redelivery");
        var guestId = await host.SeedGuestAsync(tenantId);

        var view = await host.SendAsync(tenantId, guestId, SignalKind.View, data: new JsonObject { ["productId"] = "sku-1" });
        await host.WaitProcessedAsync(tenantId, view);
        await host.RepublishAsync(view);
        var marker = await host.SendAsync(tenantId, guestId, SignalKind.Search, data: new JsonObject { ["category"] = "marker" });
        await host.WaitProcessedAsync(tenantId, marker);

        var score = await host.QueryAsync(tenantId, db => db.BehaviourAggregates
            .SingleAsync(a => a.GuestId == guestId && a.Dimension == AffinityDimension.Product, Ct));
        score.Score.ShouldBe(1.0, 1e-9, "the second delivery found the signal processed");
        host.Probe.Of<SessionStarted>().Count(s => s.GuestId == guestId).ShouldBe(1);
    }

    [Fact]
    public async Task An_identity_that_belongs_to_another_guest_merges_the_anonymous_guest_into_it()
    {
        await using var host = await IngestionTestHost.StartAsync(postgres, new Dictionary<string, string?>
        {
            ["Extraction:Mode"] = "OnReturn",
        });
        var tenantId = await host.SeedTenantAsync("merge");
        var email = EmailHash.Compute("known@example.com");
        var known = await host.SeedGuestAsync(tenantId, (Email, email));
        var anonymous = await host.SeedGuestAsync(tenantId);
        var now = DateTimeOffset.UtcNow;

        var knownView = await host.SendAsync(tenantId, known, SignalKind.View, occurredAt: now.AddMinutes(-10), data: new JsonObject { ["productId"] = "sku-1" });
        var anonView = await host.SendAsync(tenantId, anonymous, SignalKind.View, occurredAt: now.AddMinutes(-5), data: new JsonObject { ["productId"] = "sku-1" });
        var anonChat = await host.SendAsync(tenantId, anonymous, SignalKind.Chat, occurredAt: now.AddMinutes(-4), text: "do you ship to Norway?");
        await host.WaitProcessedAsync(tenantId, knownView, anonView, anonChat);

        var identity = await host.SendAsync(tenantId, anonymous, SignalKind.Identity, occurredAt: now, emailSha256: email);

        var merged = await host.Probe.WaitForAsync<IdentityLinked>(l => l.MergedGuestId == anonymous, "the merge");
        merged.GuestId.ShouldBe(known);
        merged.Kind.ShouldBe(Email);
        var change = await host.Probe.WaitForAsync<MemoryChanged>(m => m.GuestId == known && m.Source == MemoryChangeSource.Merge, "MemoryChanged for the merge");
        change.TenantId.ShouldBe(tenantId);

        // The anonymous guest's open batch moves with it and goes to extraction (the target is known).
        var ready = await host.Probe.WaitForAsync<ExtractionBatchReady>(b => b.SignalIds.Contains(anonChat.SignalId), "the moved batch");
        ready.GuestId.ShouldBe(known);
        await host.WaitProcessedAsync(tenantId, identity);

        var source = await host.QueryAsync(tenantId, db => db.Guests.SingleAsync(g => g.Id == anonymous, Ct));
        source.MergedInto.ShouldBe(known);
        var signalOwners = await host.QueryAsync(tenantId, db => db.Signals
            .Where(s => s.Id == anonView.SignalId || s.Id == anonChat.SignalId || s.Id == identity.SignalId)
            .Select(s => s.GuestId).ToListAsync(Ct));
        signalOwners.ShouldAllBe(g => g == known);
        var links = await host.QueryAsync(tenantId, db => db.IdentityLinks.Where(l => l.GuestId == anonymous).CountAsync(Ct));
        links.ShouldBe(0, "the browser id now resolves to the known guest");

        var aggregates = await host.QueryAsync(tenantId, db => db.BehaviourAggregates.Where(a => a.GuestId == anonymous || a.GuestId == known).ToListAsync(Ct));
        aggregates.ShouldAllBe(a => a.GuestId == known);
        var product = aggregates.Single(a => a.Dimension == AffinityDimension.Product && a.Key == "sku-1");
        product.ScoreAt(now, TimeSpan.FromDays(7)).ShouldBe(2.0, 0.01, "both guests' views are summed");
        (await host.QueryAsync(tenantId, db => db.GuestActivities.CountAsync(a => a.GuestId == anonymous, Ct))).ShouldBe(0);

        // A late signal for the merged guest is forwarded to the known guest.
        var late = await host.SendAsync(tenantId, anonymous, SignalKind.View, data: new JsonObject { ["productId"] = "sku-2" });
        await host.WaitProcessedAsync(tenantId, late);
        var lateOwner = await host.QueryAsync(tenantId, db => db.Signals.Where(s => s.Id == late.SignalId).Select(s => s.GuestId).SingleAsync(Ct));
        lateOwner.ShouldBe(known);
        (await host.QueryAsync(tenantId, db => db.BehaviourAggregates.AnyAsync(a => a.GuestId == known && a.Key == "sku-2", Ct))).ShouldBeTrue();
    }

    [Fact]
    public async Task Any_configured_provider_links_and_merges_guests()
    {
        // ADR-0019: the Ingestion Worker knows no provider names; it links whatever identifiers intake stored.
        await using var host = await IngestionTestHost.StartAsync(postgres);
        var tenantId = await host.SeedTenantAsync("membership");
        var membership = new IdentityKind("membershipId");
        var known = await host.SeedGuestAsync(tenantId, (membership, "SW-1042"));
        var anonymous = await host.SeedGuestAsync(tenantId);
        var view = await host.SendAsync(tenantId, anonymous, SignalKind.View, data: new JsonObject { ["productId"] = "bali" });
        await host.WaitProcessedAsync(tenantId, view);

        var login = await host.SendAsync(tenantId, anonymous, SignalKind.Identity,
            identifiers: [("membershipId", "SW-1042"), ("email", EmailHash.Compute("anna@example.com"))]);

        var merged = await host.Probe.WaitForAsync<IdentityLinked>(l => l.MergedGuestId == anonymous, "the merge");
        merged.GuestId.ShouldBe(known);
        merged.Kind.ShouldBe(membership);
        await host.WaitProcessedAsync(tenantId, login);

        var links = await host.QueryAsync(tenantId, db => db.IdentityLinks.Where(l => l.GuestId == known).Select(l => l.Kind).ToListAsync(Ct));
        links.ShouldBe([membership, IdentityKind.BrowserId, IdentityKind.BrowserId, Email], ignoreOrder: true, "its own browser id and the merged one");
        (await host.QueryAsync(tenantId, db => db.Guests.SingleAsync(g => g.Id == anonymous, Ct))).MergedInto.ShouldBe(known);
    }

    private static Task<List<ExtractionState>> ExtractionStatesAsync(IngestionTestHost host, Guid tenantId, params SignalReceived[] signals)
    {
        var ids = signals.Select(s => s.SignalId).ToList();
        return host.QueryAsync(tenantId, db => db.Signals.Where(s => ids.Contains(s.Id)).Select(s => s.ExtractionState).ToListAsync(Ct));
    }
}
