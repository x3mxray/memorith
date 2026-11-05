using Memorith.ServiceDefaults;

var builder = Host.CreateApplicationBuilder(args);
builder.AddServiceDefaults();

// Worker roles (Ingestion, Extraction, Recommendation, CdpSync, CatalogSync) are registered
// here by configuration in later tasks.

var host = builder.Build();
host.Run();
