using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Memorith.Admin.Guests;

public static class GuestServiceCollectionExtensions
{
    /// <summary>
    /// Registers the access log (<see cref="IAdminAudit"/>), the guest explorer and its fact actions. Needs persistence,
    /// the fact store (<c>AddMemorithFactStore</c>, with messaging and AI) and the identity providers (<c>AddMemorithIdentity</c>).
    /// </summary>
    public static IServiceCollection AddMemorithAdminGuests(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IAdminAudit, AdminAudit>();
        services.TryAddSingleton<GuestExplorer>();
        services.TryAddSingleton<GuestFactActions>();
        return services;
    }
}
