using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Memorith.ServiceDefaults;

/// <summary>
/// Cross-cutting defaults shared by every Memorith process.
/// This is a minimal skeleton; OpenTelemetry, resilience, service discovery and the
/// <c>/health/live</c> and <c>/health/ready</c> endpoints arrive in task T0.3.
/// </summary>
public static class ServiceDefaultsExtensions
{
    public static TBuilder AddServiceDefaults<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.AddHealthChecks();
        return builder;
    }

    public static WebApplication MapDefaultEndpoints(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.MapHealthChecks("/health");
        return app;
    }
}
