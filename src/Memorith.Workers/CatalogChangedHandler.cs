using Memorith.Core.Messages;

namespace Memorith.Workers;

/// <summary>
/// Consumes <see cref="CatalogChanged"/> so it is acknowledged rather than reported as unhandled. It is
/// observability only (Wolverine records a span and metrics per message). It must never rebuild or invalidate
/// recommendations: freshness comes from the live stock/price filter and the cache TTL (ADR-0011, §5.4).
/// </summary>
public static partial class CatalogChangedHandler
{
    public static void Handle(CatalogChanged message, ILogger<CatalogChanged> logger)
    {
        ArgumentNullException.ThrowIfNull(message);
        LogChanged(logger, message.TenantId, message.Sku, message.Change);
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Catalog changed for tenant {TenantId}: {Sku} {Change}")]
    private static partial void LogChanged(ILogger logger, Guid tenantId, string sku, CatalogChangeKind change);
}
