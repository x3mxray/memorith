using Memorith.Connectors.Sitecore;
using Memorith.Infrastructure.Caching;
using Memorith.Infrastructure.Cdp;
using Memorith.Infrastructure.Erasure;
using Memorith.Infrastructure.Extraction;
using Memorith.Infrastructure.Ingestion;
using Memorith.Infrastructure.Insights;
using Memorith.Infrastructure.Memory;
using Memorith.Infrastructure.Messaging;
using Memorith.Infrastructure.Persistence;
using Memorith.Infrastructure.Profiles;
using Memorith.Infrastructure.RecommendationData;
using Memorith.Infrastructure.Recommendations;
using Memorith.ServiceDefaults;
using Memorith.Workers;

var builder = Host.CreateApplicationBuilder(args);
builder.AddServiceDefaults();

// `Memorith.Workers cdp-check --guest <guestRef> [--write]` or `--browser <browserId> --event`: the manual check of the
// CDP connection (Cdp section), then exit. Needs no database or messaging.
if (args is [CdpCheckCommand.Name, ..])
{
    builder.Services.AddSitecoreCdp(builder.Configuration);
    return await CdpCheckCommand.RunAsync(builder.Build(), args).ConfigureAwait(false);
}
// No EF Core retrying strategy here: Wolverine's transactional handlers need explicit transactions; transient
// failures are retried by Wolverine instead (Messaging).
builder.AddMemorithPersistence(retryOnFailure: false);

// The migrate command builds the host without starting it, so the cache cleanup service never runs there.
builder.AddMemorithCaching();

// `Memorith.Workers migrate`: apply database migrations, then exit (0 on success, 1 on failure).
// The AppHost runs this before the other services start.
if (args is ["migrate", ..])
{
    return await MigrationCommand.RunAsync(builder.Build()).ConfigureAwait(false);
}

// `Memorith.Workers create-api-key --tenant <name> --name <client> [--scope <scope>]...`: create an API key
// for development or first setup, print it once and exit.
if (args is [CreateApiKeyCommand.Name, ..])
{
    return await CreateApiKeyCommand.RunAsync(builder.Build(), args).ConfigureAwait(false);
}

// `Memorith.Workers sync-catalog --tenant <name>`: one full catalog sync now (on-demand CatalogSync), then exit.
// Publish-only messaging: the command delivers its CatalogChanged messages but never joins the worker cluster.
if (args is [SyncCatalogCommand.Name, ..])
{
    builder.AddMemorithMessaging(MessagingRole.PublishOnly);
    CatalogSyncRole.Add(builder, scheduled: false);
    return await SyncCatalogCommand.RunAsync(builder.Build(), args).ConfigureAwait(false);
}

// `Memorith.Workers compute-reco-data [--tenant <name>]`: compute co_purchase and popular_items once, then exit.
// No messaging: the jobs only read signals and products and replace the two tables.
if (args is [ComputeRecoDataCommand.Name, ..])
{
    builder.Services.AddMemorithRecommendationData(builder.Configuration, scheduled: false);
    return await ComputeRecoDataCommand.RunAsync(builder.Build(), args).ConfigureAwait(false);
}

// `Memorith.Workers backfill-insights [--tenant <name>]`: record every active guest's segment memberships once (T4d.9).
if (args is [BackfillInsightsCommand.Name, ..])
{
    builder.Services.AddMemorithInsightsBackfill(builder.Configuration);
    return await BackfillInsightsCommand.RunAsync(builder.Build(), args).ConfigureAwait(false);
}

// Wolverine is registered after the migrate branch: migrate only applies EF Core migrations, and Wolverine
// creates or updates its own "wolverine" schema when the worker host starts.
// AddWolverine runs inside Memorith.Infrastructure, so Wolverine takes that as the application assembly;
// the Workers' own handlers (e.g. CatalogChangedHandler) are found only because this assembly is included.
builder.AddMemorithMessaging(MessagingRole.Processor, opts => opts.Discovery.IncludeAssembly(typeof(CatalogSyncRole).Assembly));

// Moves due facts (expires_at passed) to Expired with an audit row each; safe on every pod (Memory:Expiry).
builder.AddMemorithFactExpiry();

// GDPR erasure (T5.1), on every Workers process: GuestErased → clear CDP (when CdpSync is on here) → delete the guest's
// rows → tombstone; the erasure timer re-publishes requests whose CDP attempt failed or that nothing completed.
builder.AddMemorithErasure();

// Worker roles are registered here by configuration.
// Ingestion role (Ingestion:Enabled, default true): SignalReceived / IdentityLinked / ExtractionBatchDue handlers
// and the extraction batch timer.
builder.AddMemorithIngestion();

// Extraction role (Extraction:Enabled, default true): ExtractionBatchReady → LLM extraction → write cycle.
builder.AddMemorithExtraction();

// Recommendation role, profile update (Recommendation:Profile:Enabled, default true): MemoryChanged → guest_profile
// (facts + aggregates → filters, affinities, embedding only when the profile text changed); deferred-embedding timer.
builder.AddMemorithGuestProfiles();

// Recommendation role, session warm-up (Recommendation:WarmUp:Enabled, default true): SessionStarted → the engine runs
// for each Recommendation:Session:Slots slot and the lists go to the session cache (sliding TTL). No LLM by default.
builder.AddMemorithSessionWarmUp();

// CdpSync: Cdp:Sync:Enabled (MemoryChanged → memory* traits → the Cdp:Sinks: a MEMORITH_TRAITS event through the Edge
// proxy, and/or a standalone CDP's data extension; only when the traits changed; failures retried by a timer). ADR-0018.
if (CdpSyncExtensions.IsCdpSyncEnabled(builder.Configuration))
{
    builder.Services.AddSitecoreCdp(builder.Configuration);
    builder.AddMemorithCdpSync();
}

// Insights recorder (Insights:Record:Enabled, default true): MemoryChanged → the guest's segment memberships
// (trait_membership), from the same trait projection as the CDP sync, for GET /v1/insights/* (T4d.9).
builder.AddMemorithInsightsRecorder();

// CatalogSync: Catalog:Sync:Enabled (scheduled sync of Catalog:Sync:Tenant every Catalog:Sync:Interval).
if (CatalogSyncRole.IsEnabled(builder.Configuration))
{
    CatalogSyncRole.Add(builder, scheduled: true);
}

// RecommendationJobs: Recommendation:Jobs:Enabled (co_purchase and popular_items for Recommendation:Jobs:Tenants,
// or every tenant, every Recommendation:Jobs:Interval). One run per tenant at a time across pods (advisory lock).
builder.Services.AddMemorithRecommendationData(builder.Configuration, scheduled: true);

var host = builder.Build();
await host.RunAsync().ConfigureAwait(false);
return 0;
