using Memorith.Infrastructure.Persistence;
using Memorith.ServiceDefaults;
using Memorith.Workers;

var builder = Host.CreateApplicationBuilder(args);
builder.AddServiceDefaults();
builder.AddMemorithPersistence();

// `Memorith.Workers migrate`: apply database migrations, then exit (0 on success, 1 on failure).
// The AppHost runs this before the other services start.
if (args is ["migrate", ..])
{
    return await MigrationCommand.RunAsync(builder.Build()).ConfigureAwait(false);
}

// Worker roles (Ingestion, Extraction, Recommendation, CdpSync, CatalogSync) are registered
// here by configuration in later tasks.

var host = builder.Build();
await host.RunAsync().ConfigureAwait(false);
return 0;
