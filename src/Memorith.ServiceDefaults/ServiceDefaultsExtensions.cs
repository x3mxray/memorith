using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Memorith.ServiceDefaults;

/// <summary>
/// Cross-cutting defaults shared by every Memorith process (Api, Workers, Admin):
/// OpenTelemetry (logs, metrics, traces; OTLP export when <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> is set),
/// health checks, service discovery and the standard HTTP resilience handler.
/// </summary>
public static class ServiceDefaultsExtensions
{
    /// <summary>Liveness endpoint: only checks tagged <see cref="LiveTag"/> run (the process is up).</summary>
    public const string LivenessPath = "/health/live";

    /// <summary>Readiness endpoint: every registered check runs (database, cache, broker, ...).</summary>
    public const string ReadinessPath = "/health/ready";

    /// <summary>Tag for health checks that belong to the liveness probe.</summary>
    public const string LiveTag = "live";

    /// <summary>Prefix for Memorith's own <c>ActivitySource</c> and <c>Meter</c> names.</summary>
    public const string TelemetryPrefix = "Memorith.";

    /// <summary>Meter and <c>ActivitySource</c> of the AI layer (T0.7): tokens, cost and latency by role.</summary>
    public const string AiTelemetryName = "Memorith.Ai";

    /// <summary>Meter and <c>ActivitySource</c> of the cache layer (T0.6): L1/L2 hits, misses and latency.</summary>
    public const string CacheTelemetryName = "Memorith.Cache";

    /// <summary><c>ActivitySource</c> of Wolverine messaging (T0.5): one span per sent, received and handled message.</summary>
    public const string MessagingActivitySourceName = "Wolverine";

    /// <summary>Wolverine's meters are named <c>Wolverine:{ServiceName}</c> (T0.5): message counts, durations, failures.</summary>
    public const string MessagingMeterPattern = "Wolverine:*";

    /// <summary>
    /// Environment variable (or configuration key) listing extra JSON settings files, separated by <c>;</c>
    /// (<see cref="AddSettingsFiles"/>). The AppHost sets it from its <c>Settings</c> option.
    /// </summary>
    public const string SettingsFilesVariable = "MEMORITH_SETTINGS";

    public static TBuilder AddServiceDefaults<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.AddSettingsFiles();
        builder.ConfigureOpenTelemetry();
        builder.AddDefaultHealthChecks();

        builder.Services.AddServiceDiscovery();
        builder.Services.ConfigureHttpClientDefaults(http =>
        {
            http.AddStandardResilienceHandler();
            http.AddServiceDiscovery();
        });

        return builder;
    }

    /// <summary>
    /// Layers the JSON files listed in <see cref="SettingsFilesVariable"/> (separated by <c>;</c>, later files win) just
    /// above <c>appsettings.{Environment}.json</c>, so user-secrets, the environment and the command line still override
    /// them. Used for a tenant's settings, such as <c>samples/verticals/travel/appsettings.travel.json</c> (T4d.4).
    /// A relative path is resolved against the content root. A listed file that doesn't exist stops the start.
    /// </summary>
    public static TBuilder AddSettingsFiles<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        var value = builder.Configuration[SettingsFilesVariable];
        if (string.IsNullOrWhiteSpace(value))
        {
            return builder;
        }

        var sources = builder.Configuration.Sources;
        var appSettings = new[] { "appsettings.json", $"appsettings.{builder.Environment.EnvironmentName}.json" };
        var index = 0;
        for (var i = 0; i < sources.Count; i++)
        {
            if (sources[i] is JsonConfigurationSource { Path: { } path } && appSettings.Contains(path, StringComparer.OrdinalIgnoreCase))
            {
                index = i + 1;
            }
        }

        foreach (var file in value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var fullPath = Path.GetFullPath(file, builder.Environment.ContentRootPath);
            if (!File.Exists(fullPath))
            {
                throw new FileNotFoundException($"{SettingsFilesVariable} lists a settings file that does not exist: {fullPath}", fullPath);
            }

            var source = new JsonConfigurationSource
            {
                FileProvider = new PhysicalFileProvider(Path.GetDirectoryName(fullPath)!),
                Path = Path.GetFileName(fullPath),
                Optional = false,
                ReloadOnChange = false,
            };
            sources.Insert(index++, source);
        }

        return builder;
    }

    public static TBuilder ConfigureOpenTelemetry<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Logging.AddOpenTelemetry(logging =>
        {
            logging.IncludeFormattedMessage = true;
            logging.IncludeScopes = true;
        });

        builder.Services.AddOpenTelemetry()
            .WithMetrics(metrics => metrics
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation()
                .AddMeter(AiTelemetryName)
                .AddMeter(CacheTelemetryName)
                .AddMeter(TelemetryPrefix + "*")
                .AddMeter(MessagingMeterPattern))
            .WithTracing(tracing => tracing
                .AddSource(builder.Environment.ApplicationName)
                .AddSource(AiTelemetryName)
                .AddSource(CacheTelemetryName)
                .AddSource(TelemetryPrefix + "*")
                .AddSource(MessagingActivitySourceName)
                .AddAspNetCoreInstrumentation(options =>
                    // Probes would otherwise flood the trace store.
                    options.Filter = context =>
                        !context.Request.Path.StartsWithSegments("/health", StringComparison.OrdinalIgnoreCase))
                .AddHttpClientInstrumentation());

        builder.AddOpenTelemetryExporters();
        return builder;
    }

    private static void AddOpenTelemetryExporters<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        // Aspire sets OTEL_EXPORTER_OTLP_ENDPOINT for every resource; in other hosts it is set by the deployment.
        if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            builder.Services.AddOpenTelemetry().UseOtlpExporter();
        }
    }

    public static TBuilder AddDefaultHealthChecks<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.AddHealthChecks()
            .AddCheck("self", () => HealthCheckResult.Healthy(), [LiveTag]);

        return builder;
    }

    /// <summary>
    /// Maps <c>/health/live</c> (checks tagged <c>live</c>) and <c>/health/ready</c> (all checks).
    /// Both are mapped in every environment because container orchestrators probe them;
    /// they report status only, never check details. They allow anonymous access, so a fallback
    /// authorization policy (Memorith Admin) never hides them from the probes.
    /// </summary>
    public static WebApplication MapDefaultEndpoints(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.MapHealthChecks(LivenessPath, new HealthCheckOptions
        {
            Predicate = registration => registration.Tags.Contains(LiveTag),
        }).AllowAnonymous();
        app.MapHealthChecks(ReadinessPath).AllowAnonymous();

        return app;
    }
}
