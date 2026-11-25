using System.Collections.Concurrent;
using Memorith.Core.Verticals;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Memorith.Infrastructure.Verticals;

/// <summary>
/// The tenant's pack from the <c>Vertical</c> section: <c>Tenants:{tenantId}:Pack</c>, else <c>Pack</c> (default
/// <c>retail</c>), loaded once and cached; a configuration reload clears the cache.
/// </summary>
public sealed class VerticalPackProvider : IVerticalPackProvider, IDisposable
{
    private readonly IOptionsMonitor<VerticalOptions> _options;
    private readonly VerticalPackLoader _loader;
    private readonly ConcurrentDictionary<Guid, VerticalPack> _byTenant = new();
    private readonly ConcurrentDictionary<string, VerticalPack> _shared = new(StringComparer.Ordinal);
    private readonly IDisposable? _onChange;

    public VerticalPackProvider(IOptionsMonitor<VerticalOptions> options, VerticalPackLoader loader)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(loader);
        _options = options;
        _loader = loader;
        _onChange = options.OnChange(_ =>
        {
            _byTenant.Clear();
            _shared.Clear();
        });
    }

    public VerticalPack Get(Guid tenantId) => _byTenant.GetOrAdd(tenantId, Resolve);

    public void Dispose() => _onChange?.Dispose();

    private VerticalPack Resolve(Guid tenantId)
    {
        var options = _options.CurrentValue;
        var key = tenantId.ToString("D");
        if (!options.Tenants.TryGetValue(key, out var tenant))
        {
            // No tenant entry: every such tenant shares the default pack.
            return _shared.GetOrAdd(options.Pack, name => _loader.Load(name));
        }

        return _loader.Load(VerticalOptionsValidator.PackOf(tenant, options), key);
    }
}

/// <summary>
/// Startup validation (<c>ValidateOnStart</c>): loads the default pack and every configured tenant's pack with its
/// overrides, so an unknown predicate semantics, a duplicate item kind or a rule naming an unknown kind or attribute
/// stops the process with the full list of problems instead of silently doing nothing.
/// </summary>
public sealed class VerticalOptionsValidator(VerticalPackLoader loader) : IValidateOptions<VerticalOptions>
{
    public ValidateOptionsResult Validate(string? name, VerticalOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = new List<string>();
        Check(() => loader.Load(options.Pack), errors);
        foreach (var (key, tenant) in options.Tenants)
        {
            if (!Guid.TryParse(key, out _))
            {
                errors.Add($"Vertical:Tenants:{key}: the key must be a tenant id (GUID).");
                continue;
            }

            Check(() => loader.Load(PackOf(tenant, options), key), errors);
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    internal static string PackOf(TenantVerticalOptions tenant, VerticalOptions options) =>
        string.IsNullOrWhiteSpace(tenant.Pack) ? options.Pack : tenant.Pack.Trim();

    private static void Check(Action load, List<string> errors)
    {
        try
        {
            load();
        }
        catch (VerticalPackException ex)
        {
            errors.Add(ex.Message);
        }
    }
}

public static class VerticalExtensions
{
    /// <summary>
    /// Registers <see cref="IVerticalPackProvider"/> from the <c>Vertical</c> section, validated at startup. Called by
    /// every registration that reads a pack (fact store, extraction, profiles, recommendations); safe to call twice.
    /// </summary>
    public static IServiceCollection AddMemorithVerticals(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (services.Any(d => d.ServiceType == typeof(VerticalPackLoader)))
        {
            return services;
        }

        services.AddOptions<VerticalOptions>()
            .Configure<IServiceProvider>((options, sp) => sp.GetService<IConfiguration>()?.GetSection(VerticalOptions.SectionName).Bind(options))
            .ValidateOnStart();

        // Any configuration reload clears the provider's cache (pack overrides are read from the whole configuration).
        services.AddSingleton<IOptionsChangeTokenSource<VerticalOptions>>(sp =>
            new ConfigurationChangeTokenSource<VerticalOptions>(sp.GetService<IConfiguration>() ?? new ConfigurationBuilder().Build()));
        services.AddSingleton(sp => new VerticalPackLoader(
            sp.GetService<IConfiguration>() ?? new ConfigurationBuilder().Build(),
            sp.GetService<IHostEnvironment>()?.ContentRootPath));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<VerticalOptions>, VerticalOptionsValidator>());
        services.TryAddSingleton<IVerticalPackProvider, VerticalPackProvider>();
        return services;
    }
}
