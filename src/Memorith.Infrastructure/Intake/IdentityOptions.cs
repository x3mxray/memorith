using Memorith.Core.Guests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Memorith.Infrastructure.Intake;

/// <summary>
/// The <c>Identity</c> section (ADR-0019): the identity providers a site accepts besides the built-in
/// <c>browser_id</c> and <c>cdp_guest_ref</c>. <c>Providers</c> applies to every tenant; a tenant with its own
/// <c>Tenants:{tenantId}:Providers</c> gets exactly those instead.
/// </summary>
/// <example>
/// <code>
/// "Identity": { "Providers": { "email": { "Hash": "Sha256" }, "membershipId": { } } }
/// </code>
/// </example>
public sealed class IdentityOptions
{
    public const string SectionName = "Identity";

    /// <summary>The providers by name (<c>email</c>, <c>membershipId</c>, ...).</summary>
    public Dictionary<string, IdentityProviderOptions> Providers { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Per tenant (keyed by tenant id): providers that replace <see cref="Providers"/>.</summary>
    public Dictionary<string, IdentityTenantOptions> Tenants { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Every configuration error, for start-up validation; empty when valid.</summary>
    public IReadOnlyList<string> Errors()
    {
        var errors = new List<string>();
        Check($"{SectionName}:Providers", Providers, errors);
        foreach (var (key, tenant) in Tenants)
        {
            if (!Guid.TryParse(key, out _))
            {
                errors.Add($"{SectionName}:Tenants:{key}: the key must be a tenant id (GUID).");
            }

            Check($"{SectionName}:Tenants:{key}:Providers", tenant.Providers, errors);
        }

        return errors;
    }

    internal static IdentityProviderSet ToSet(Dictionary<string, IdentityProviderOptions> providers) =>
        new(providers
            .Where(p => p.Value.Enabled)
            .Select(p => new IdentityProvider(
                new IdentityKind(p.Key),
                p.Value.Hash,
                string.IsNullOrWhiteSpace(p.Value.DataMember) ? null : p.Value.DataMember.Trim())));

    private static void Check(string path, Dictionary<string, IdentityProviderOptions> providers, List<string> errors)
    {
        foreach (var (name, provider) in providers)
        {
            if (!IdentityKind.IsValidName(name))
            {
                errors.Add($"{path}:{name}: a provider name is 1–{IdentityKind.MaxLength} letters, digits or '_', starting with a letter.");
                continue;
            }

            var kind = new IdentityKind(name);
            if (string.Equals(name, IdentityKind.BrowserId.Name, StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, IdentityKind.CdpGuestRef.Name, StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"{path}:{name}: '{kind}' is built in and can't be configured.");
            }

            // The privacy rule "emails only as SHA-256 hashes" can't be configured away.
            if (string.Equals(name, EmailProvider, StringComparison.OrdinalIgnoreCase) && provider.Hash != IdentityHash.Sha256)
            {
                errors.Add($"{path}:{name}: the email provider must use Hash = Sha256.");
            }

            if (provider.DataMember is { } member && string.IsNullOrWhiteSpace(member))
            {
                errors.Add($"{path}:{name}: DataMember must not be blank.");
            }
        }
    }

    /// <summary>The provider that the events API's <c>email</c> field is shorthand for.</summary>
    public const string EmailProvider = "email";
}

/// <summary>One identity provider.</summary>
public sealed class IdentityProviderOptions
{
    /// <summary>False switches a provider off (for example one set by a shared settings file).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How its ids are stored; <c>Sha256</c> is required for <c>email</c>.</summary>
    public IdentityHash Hash { get; set; } = IdentityHash.None;

    /// <summary>An event <c>data</c> member that also carries this identity (e.g. <c>ordercloudUserId</c>).</summary>
    public string? DataMember { get; set; }
}

/// <summary><c>Identity:Tenants:{tenantId}</c>.</summary>
public sealed class IdentityTenantOptions
{
    public Dictionary<string, IdentityProviderOptions> Providers { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary><see cref="IIdentityProviders"/> from <see cref="IdentityOptions"/>, built once.</summary>
internal sealed class ConfiguredIdentityProviders : IIdentityProviders
{
    private readonly IdentityProviderSet defaults;
    private readonly Dictionary<Guid, IdentityProviderSet> tenants;

    public ConfiguredIdentityProviders(IOptions<IdentityOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var value = options.Value;
        defaults = IdentityOptions.ToSet(value.Providers);
        tenants = value.Tenants
            .Where(t => Guid.TryParse(t.Key, out _))
            .ToDictionary(t => Guid.Parse(t.Key), t => IdentityOptions.ToSet(t.Value.Providers));
    }

    public IdentityProviderSet Get(Guid tenantId) => tenants.GetValueOrDefault(tenantId, defaults);
}

public static class IdentityExtensions
{
    /// <summary>Registers <see cref="IIdentityProviders"/> from the <c>Identity</c> section, validated on start.</summary>
    public static IServiceCollection AddMemorithIdentity(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<IdentityOptions>()
            .Bind(configuration.GetSection(IdentityOptions.SectionName))
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<IdentityOptions>, IdentityOptionsValidator>());
        services.TryAddSingleton<IIdentityProviders, ConfiguredIdentityProviders>();
        return services;
    }
}

internal sealed class IdentityOptionsValidator : IValidateOptions<IdentityOptions>
{
    public ValidateOptionsResult Validate(string? name, IdentityOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = options.Errors();
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
