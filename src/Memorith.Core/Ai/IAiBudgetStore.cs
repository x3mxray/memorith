namespace Memorith.Core.Ai;

/// <summary>
/// Daily token counters per tenant, used by the budget guard. The default implementation is
/// in-memory (per process); a shared store (Postgres or Valkey) can replace it for multi-instance
/// deployments.
/// </summary>
public interface IAiBudgetStore
{
    /// <summary>Tokens the tenant has used on <paramref name="day"/> (UTC).</summary>
    ValueTask<long> GetUsedTokensAsync(string tenantId, DateOnly day, CancellationToken cancellationToken = default);

    /// <summary>Adds <paramref name="tokens"/> to the tenant's counter for <paramref name="day"/> and returns the new total.</summary>
    ValueTask<long> AddTokensAsync(string tenantId, DateOnly day, long tokens, CancellationToken cancellationToken = default);
}
