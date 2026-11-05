using Memorith.Core.Messages;
using Memorith.Core.Tenancy;

namespace Memorith.Infrastructure.Messaging;

/// <summary>
/// Wolverine middleware for every <see cref="IMemorithMessage"/> handler: sets the scope's
/// <see cref="ITenantContext"/> from the message before the handler runs, so the tenant query filter and
/// write checks of <c>MemorithDbContext</c> apply to the handler's work.
/// </summary>
/// <remarks>
/// Takes <see cref="ITenantContext"/> (not <see cref="TenantContext"/>) so that the generated handler code
/// resolves a single tenant variable from the message scope, shared with the handler's own dependencies.
/// </remarks>
public static class TenantContextMiddleware
{
    public static void Before(IMemorithMessage message, ITenantContext tenantContext)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (tenantContext is not TenantContext settable)
        {
            throw new InvalidOperationException(
                $"The scoped {nameof(ITenantContext)} must be the default {nameof(TenantContext)} so handlers can run for the message's tenant.");
        }

        settable.SetTenant(message.TenantId);
    }
}
