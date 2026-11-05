using Memorith.Core.Intake;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Memorith.Infrastructure.Intake;

/// <summary>The <c>Consent</c> configuration section.</summary>
public sealed class ConsentOptions
{
    public const string SectionName = "Consent";

    /// <summary>
    /// What the stub decides when the caller sends no consent state with an event. Default false:
    /// no stated consent means no personalization.
    /// </summary>
    public bool GrantWhenNotStated { get; set; }
}

/// <summary>
/// Stand-in consent gate until the consent source is decided (blocker B3). It trusts the consent state
/// the caller (the site head, which reads the CMP) sends with each event, and falls back to
/// <see cref="ConsentOptions.GrantWhenNotStated"/>. Replace it with a CMP- or CDP-backed provider before
/// production.
/// </summary>
internal sealed class StubConsentProvider(IOptionsMonitor<ConsentOptions> options) : IConsentProvider
{
    public ValueTask<bool> IsGrantedAsync(ConsentQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        return ValueTask.FromResult(query.StatedByCaller ?? options.CurrentValue.GrantWhenNotStated);
    }
}

public static class ConsentExtensions
{
    /// <summary>Registers the consent gate (<see cref="IConsentProvider"/>) from the <c>Consent</c> section.</summary>
    public static IServiceCollection AddMemorithConsent(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<ConsentOptions>().Bind(configuration.GetSection(ConsentOptions.SectionName));
        services.TryAddSingleton<IConsentProvider, StubConsentProvider>();
        return services;
    }
}
