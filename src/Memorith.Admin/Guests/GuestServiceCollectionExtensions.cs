using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Memorith.Admin.Guests;

public static class GuestServiceCollectionExtensions
{
    /// <summary>
    /// Registers the access log (<see cref="IAdminAudit"/>), the guest explorer, its fact actions and the Memory
    /// Inspector's reads and options. Needs persistence,
    /// the fact store (<c>AddMemorithFactStore</c>, with messaging and AI) and the identity providers (<c>AddMemorithIdentity</c>).
    /// </summary>
    public static IServiceCollection AddMemorithAdminGuests(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IAdminAudit, AdminAudit>();
        services.TryAddSingleton<GuestExplorer>();
        services.TryAddSingleton<GuestFactActions>();
        services.TryAddSingleton<GuestErasureAction>();

        // The Memory Inspector (T4d.7): the explorer's reads, polled every Admin:Inspector:PollInterval.
        services.TryAddSingleton<IMemoryInspectorSource>(sp => sp.GetRequiredService<GuestExplorer>());
        services.TryAddSingleton<MemoryInspectorTelemetry>();
        services.AddOptions<MemoryInspectorOptions>()
            .BindConfiguration(MemoryInspectorOptions.SectionName)
            .ValidateDataAnnotations()
            .ValidateOnStart();
        return services;
    }
}
