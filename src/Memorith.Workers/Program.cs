using Memorith.Infrastructure.Caching;
using Memorith.Infrastructure.Ingestion;
using Memorith.Infrastructure.Memory;
using Memorith.Infrastructure.Messaging;
using Memorith.Infrastructure.Persistence;
using Memorith.ServiceDefaults;
using Memorith.Workers;

var builder = Host.CreateApplicationBuilder(args);
builder.AddServiceDefaults();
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

// Wolverine is registered after the migrate branch: migrate only applies EF Core migrations, and Wolverine
// creates or updates its own "wolverine" schema when the worker host starts.
builder.AddMemorithMessaging(MessagingRole.Processor);

// Moves due facts (expires_at passed) to Expired with an audit row each; safe on every pod (Memory:Expiry).
builder.AddMemorithFactExpiry();

// Ingestion role (Ingestion:Enabled, default true): SignalReceived / IdentityLinked / ExtractionBatchDue handlers
// and the extraction batch timer.
builder.AddMemorithIngestion();

// The other worker roles (Extraction, Recommendation, CdpSync, CatalogSync) are registered
// here by configuration in later tasks.

var host = builder.Build();
await host.RunAsync().ConfigureAwait(false);
return 0;
