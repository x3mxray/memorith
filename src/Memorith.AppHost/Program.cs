using Microsoft.Extensions.Configuration;

var builder = DistributedApplication.CreateBuilder(args);

// Switches that change the shape of the application model are read when the model is built,
// so they come from configuration rather than from deferred parameter values. Both follow the
// Aspire parameter convention (Parameters:<Name>), so they can be set the same way as any
// parameter: appsettings.json, user-secrets, the environment (Parameters__UseValkey=true)
// or the command line (--Parameters:UseValkey=true, or the short form --UseValkey true).
var useValkey = IsEnabled(builder.Configuration, "UseValkey");
var usePgAdmin = IsEnabled(builder.Configuration, "UsePgAdmin");

// A tenant's settings files, layered over each service's appsettings (T4d.4), separated by ';' and relative to the
// repository root: --Settings samples/verticals/travel/appsettings.travel.json (or Parameters:Settings). Passed to Api,
// Workers and Admin as MEMORITH_SETTINGS with absolute paths; user-secrets and the environment still win over them.
var settingsFiles = SettingsFiles(builder.Configuration, builder.AppHostDirectory);

// Message transport for Wolverine (Messaging:Transport = postgres | rabbitmq | azureservicebus | kafka).
// Only the Postgres transport runs locally; brokers are added to the model with T5.4.
// The default ("postgres") lives in appsettings.json under Parameters:Broker, so any configuration
// source can override it; a value given to AddParameter in code would be a constant instead.
var broker = builder.AddParameter("Broker");

// OpenAI key for local runs: `dotnet user-secrets set "Ai:Providers:openai:ApiKey" <key> --project src/Memorith.AppHost`.
// Passed to every service as a secret parameter (masked in the dashboard). Without it the services still start;
// AI calls fail with a "Missing API key" error, and the catalog sync leaves products un-embedded.
var openAiKeyValue = builder.Configuration["Ai:Providers:openai:ApiKey"];
var openAiKey = string.IsNullOrWhiteSpace(openAiKeyValue)
    ? null
    : builder.AddParameter("openai-api-key", openAiKeyValue, secret: true);

var postgres = builder.AddPostgres("postgres")
    .WithImage("pgvector/pgvector")
    .WithImageTag("pg17")
    .WithDataVolume("memorith-postgres-data")
    // Bind the container endpoints to IPv4. With the default "localhost", connection strings say
    // Host=localhost, clients try ::1 first, and on Windows the DCP proxy's ::1 listener accepts the
    // connection but never reaches the container: the migrator timed out after 15 s (observed in T0.3).
    .WithEndpoint("tcp", endpoint => endpoint.TargetHost = "127.0.0.1");

if (usePgAdmin)
{
    postgres.WithPgAdmin();
}

var database = postgres.AddDatabase("memorith");

var valkey = useValkey
    ? builder.AddValkey("valkey")
        .WithDataVolume("memorith-valkey-data")
        .WithEndpoint("tcp", endpoint => endpoint.TargetHost = "127.0.0.1")
    : null;

// Applies EF Core migrations, then exits (Memorith.Workers `migrate`, implemented in T0.4).
// Every service waits for it to complete before it starts.
var migrator = builder.AddProject<Projects.Memorith_Workers>("migrator")
    .WithArgs("migrate")
    .WithReference(database)
    .WaitFor(database);

// Health probes use the plain-http endpoint, as Kubernetes probes do, so a local run does not
// depend on the ASP.NET Core development certificate being trusted.
builder.AddProject<Projects.Memorith_Api>("api")
    .WithExternalHttpEndpoints()
    .WithHttpHealthCheck("/health/ready", endpointName: "http")
    .WithMemorithDefaults(database, valkey, broker, migrator, openAiKey, settingsFiles);

var workers = builder.AddProject<Projects.Memorith_Workers>("workers")
    .WithMemorithDefaults(database, valkey, broker, migrator, openAiKey, settingsFiles);

// Experience Edge credentials for Catalog:Source = edge (T4d.3), workers only:
// `dotnet user-secrets set "Catalog:Edge:ApiKey" <key> --project src/Memorith.AppHost` (or Catalog:Edge:ContextId).
foreach (var (key, parameter) in new[] { ("ApiKey", "edge-api-key"), ("ContextId", "edge-context-id") })
{
    var value = builder.Configuration[$"Catalog:Edge:{key}"];
    if (!string.IsNullOrWhiteSpace(value))
    {
        workers.WithEnvironment($"Catalog__Edge__{key}", builder.AddParameter(parameter, value, secret: true));
    }
}

// Sitecore CDP REST credentials (T4.1), workers only (the CdpSync role and `cdp-check`):
// `dotnet user-secrets set "Cdp:ClientKey" <key> --project src/Memorith.AppHost`, likewise Cdp:ApiToken and Cdp:BaseUrl
// (the tenant's region, e.g. https://api-engage-eu.sitecorecloud.io). The base URL isn't secret but travels the same way.
foreach (var (key, parameter, secret) in new[] { ("ClientKey", "cdp-client-key", true), ("ApiToken", "cdp-api-token", true), ("BaseUrl", "cdp-base-url", false) })
{
    var value = builder.Configuration[$"Cdp:{key}"];
    if (!string.IsNullOrWhiteSpace(value))
    {
        workers.WithEnvironment($"Cdp__{key}", builder.AddParameter(parameter, value, secret: secret));
    }
}

// The CdpSync role (T4.2, ADR-0018), workers only, when set in the AppHost's configuration or user-secrets:
// Cdp:Sync:Enabled, Cdp:Sinks:0 (event | dataExtension), and for the event sink Cdp:Events:ContextId (the site's Live
// context ID, kept as a secret like Catalog:Edge:ContextId) and Cdp:Events:SiteId (the site's analytics identifier).
foreach (var (key, parameter, secret) in new[]
{
    ("Sync:Enabled", "cdp-sync-enabled", false), ("Sinks:0", "cdp-sink", false),
    ("Events:ContextId", "cdp-events-context-id", true), ("Events:SiteId", "cdp-events-site-id", false),
})
{
    var value = builder.Configuration[$"Cdp:{key}"];
    if (!string.IsNullOrWhiteSpace(value))
    {
        workers.WithEnvironment($"Cdp__{key.Replace(":", "__", StringComparison.Ordinal)}", builder.AddParameter(parameter, value, secret: secret));
    }
}

// Applies the admin identity migrations (schema admin_identity, `Memorith.Admin migrate`), then exits. A separate
// resource because the workers must not reference the admin identity store; it runs after the main migrator, whose
// AddDatabaseRoles migration creates the database roles. No launch profile: it serves nothing, and the profile's
// fixed port would clash with the admin service.
// Optional first admin for local runs: `dotnet user-secrets set Parameters:admin-password <password> --project src/Memorith.AppHost`
// (user name: Parameters:admin-user, default "admin"). It is created once, if missing; the password is never changed afterwards.
var adminMigrator = builder.AddProject<Projects.Memorith_Admin>("admin-migrator", launchProfileName: null)
    .WithArgs("migrate")
    .WithReference(database)
    .WaitFor(database)
    .WaitForCompletion(migrator);

var adminPasswordValue = builder.Configuration["Parameters:admin-password"];
if (!string.IsNullOrEmpty(adminPasswordValue))
{
    var adminPassword = builder.AddParameter("admin-password", adminPasswordValue, secret: true);
    adminMigrator
        .WithEnvironment("Admin__Seed__User", builder.Configuration["Parameters:admin-user"] ?? "admin")
        .WithEnvironment("MEMORITH_ADMIN_PASSWORD", adminPassword);
}

builder.AddProject<Projects.Memorith_Admin>("admin")
    .WithExternalHttpEndpoints()
    .WithHttpHealthCheck("/health/ready", endpointName: "http")
    .WithMemorithDefaults(database, valkey, broker, migrator, openAiKey, settingsFiles)
    .WaitForCompletion(adminMigrator);

builder.Build().Run();

// The short form (--UseValkey true) wins over Parameters:UseValkey; both default to false.
static bool IsEnabled(IConfiguration configuration, string name) =>
    bool.TryParse(configuration[name] ?? configuration[$"Parameters:{name}"], out var enabled) && enabled;

// --Settings (or Parameters:Settings): files relative to the repository root (the folder holding Memorith.slnx), as
// absolute paths joined by ';'; null when none is set. A missing file stops the AppHost before anything starts.
static string? SettingsFiles(IConfiguration configuration, string appHostDirectory)
{
    var value = configuration["Settings"] ?? configuration["Parameters:Settings"];
    if (string.IsNullOrWhiteSpace(value))
    {
        return null;
    }

    var root = new DirectoryInfo(appHostDirectory);
    while (root is not null && !File.Exists(Path.Combine(root.FullName, "Memorith.slnx")))
    {
        root = root.Parent;
    }

    var baseDirectory = root?.FullName ?? appHostDirectory;
    var files = value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(file => Path.GetFullPath(file, baseDirectory))
        .ToList();
    foreach (var file in files.Where(f => !File.Exists(f)))
    {
        throw new FileNotFoundException($"--Settings lists a file that does not exist: {file}", file);
    }

    return string.Join(';', files);
}

internal static class MemorithResourceExtensions
{
    /// <summary>Wiring shared by the Api, Workers and Admin services.</summary>
    public static IResourceBuilder<ProjectResource> WithMemorithDefaults(
        this IResourceBuilder<ProjectResource> service,
        IResourceBuilder<PostgresDatabaseResource> database,
        IResourceBuilder<ValkeyResource>? valkey,
        IResourceBuilder<ParameterResource> broker,
        IResourceBuilder<ProjectResource> migrator,
        IResourceBuilder<ParameterResource>? openAiKey,
        string? settingsFiles)
    {
        service
            .WithReference(database)
            .WaitFor(database)
            .WaitForCompletion(migrator)
            .WithEnvironment("Messaging__Transport", broker);

        if (settingsFiles is not null)
        {
            service.WithEnvironment("MEMORITH_SETTINGS", settingsFiles);
        }

        if (openAiKey is not null)
        {
            service.WithEnvironment("Ai__Providers__openai__ApiKey", openAiKey);
        }

        if (valkey is not null)
        {
            service
                .WithReference(valkey)
                .WaitFor(valkey)
                .WithEnvironment("Cache__L2", "valkey");
        }

        return service;
    }
}
