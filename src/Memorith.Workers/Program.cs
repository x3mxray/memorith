using Memorith.Infrastructure.Caching;
using Memorith.Infrastructure.Memory;
using Memorith.Infrastructure.Messaging;
using Memorith.Infrastructure.Persistence;
using Memorith.ServiceDefaults;
using Memorith.Workers;

var builder = Host.CreateApplicationBuilder(args);
builder.AddServiceDefaults();
builder.AddMemorithPersistence();

// The migrate command builds the host without starting it, so the cache cleanup service never runs there.
builder.AddMemorithCaching();

// `Memorith.Workers migrate`: apply database migrations, then exit (0 on success, 1 on failure).
// The AppHost runs this before the other services start.
if (args is ["migrate", ..])
{
    return await MigrationCommand.RunAsync(builder.Build()).ConfigureAwait(false);
}

// Wolverine is registered after the migrate branch: migrate only applies EF Core migrations, and Wolverine
// creates or updates its own "wolverine" schema when the worker host starts.
builder.AddMemorithMessaging(MessagingRole.Processor);

// Moves due facts (expires_at passed) to Expired with an audit row each; safe on every pod (Memory:Expiry).
builder.AddMemorithFactExpiry();

// Worker roles (Ingestion, Extraction, Recommendation, CdpSync, CatalogSync) are registered
// here by configuration in later tasks.

var host = builder.Build();
await host.RunAsync().ConfigureAwait(false);
return 0;
