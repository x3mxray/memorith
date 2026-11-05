using System.Collections.Concurrent;
using Memorith.Core.Ai;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Memorith.Infrastructure.Ai;

/// <summary>
/// Enforces the daily token budget per tenant and records the token and cost metrics.
/// The tenant comes from the ambient <see cref="AiCallContext"/>; calls made outside one are
/// metered under the tenant tag <see cref="AiTelemetry.NoTenant"/> and are not budget-limited.
/// </summary>
public sealed partial class AiUsageTracker(
    IAiBudgetStore budgetStore,
    AiTelemetry telemetry,
    AiCostCalculator costCalculator,
    IOptions<AiOptions> options,
    TimeProvider timeProvider,
    ILogger<AiUsageTracker>? logger = null)
{
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;
    private readonly long _dailyLimit = options.Value.Budget.DailyTokenLimitPerTenant;
    private readonly ConcurrentDictionary<string, bool> _unpricedModels = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Throws <see cref="BudgetExceededException"/> when the current tenant has no tokens left today.</summary>
    public async ValueTask EnsureWithinBudgetAsync(CancellationToken cancellationToken)
    {
        var tenantId = AiCallContext.Current?.TenantId;
        if (tenantId is null || _dailyLimit <= 0)
        {
            return;
        }

        var day = Today();
        var used = await budgetStore.GetUsedTokensAsync(tenantId, day, cancellationToken).ConfigureAwait(false);
        if (used >= _dailyLimit)
        {
            LogBudgetExceeded(_logger, tenantId, used, _dailyLimit);
            throw new BudgetExceededException(tenantId, day, used, _dailyLimit);
        }
    }

    /// <summary>Records the usage of a finished call: metrics, then the tenant's budget counter.</summary>
    public async ValueTask RecordAsync(AiRole role, string model, UsageDetails? usage, CancellationToken cancellationToken)
    {
        if (usage is null)
        {
            return;
        }

        var context = AiCallContext.Current;
        var tokens = AiTokenCounts.From(usage);
        var roleTag = new KeyValuePair<string, object?>(AiTelemetry.RoleTag, (context?.RoleTag ?? role).ToString());
        var modelTag = new KeyValuePair<string, object?>(AiTelemetry.ModelTag, model);
        var tenantTag = new KeyValuePair<string, object?>(AiTelemetry.TenantTag, context?.TenantId ?? AiTelemetry.NoTenant);

        AddTokens(tokens.UncachedInput, "input");
        AddTokens(tokens.CachedInput, "cached_input");
        AddTokens(tokens.Output, "output");

        var cost = costCalculator.Estimate(model, usage);
        if (cost is { } usd)
        {
            telemetry.CostUsd.Add((double)usd, roleTag, modelTag, tenantTag);
        }
        else if (_unpricedModels.TryAdd(model, true))
        {
            LogNoPrice(_logger, model);
        }

        if (context is not null && tokens.Total > 0)
        {
            // Not cancellable: the tokens are spent whether or not the caller still waits.
            await budgetStore.AddTokensAsync(context.TenantId, Today(), tokens.Total, CancellationToken.None).ConfigureAwait(false);
        }

        void AddTokens(long count, string type)
        {
            if (count > 0)
            {
                telemetry.Tokens.Add(count, roleTag, modelTag, tenantTag, new(AiTelemetry.TokenTypeTag, type));
            }
        }
    }

    private DateOnly Today() => DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);

    [LoggerMessage(Level = LogLevel.Warning, Message = "AI budget exceeded for tenant {TenantId}: {UsedTokens} of {DailyLimit} tokens used today")]
    private static partial void LogBudgetExceeded(ILogger logger, string tenantId, long usedTokens, long dailyLimit);

    [LoggerMessage(Level = LogLevel.Warning, Message = "No Ai:Pricing entry for model {Model}; its cost is not reported")]
    private static partial void LogNoPrice(ILogger logger, string model);
}

/// <summary>Per-process daily token counters. Old days are dropped as new days start.</summary>
public sealed class InMemoryAiBudgetStore : IAiBudgetStore
{
    private readonly ConcurrentDictionary<(string TenantId, DateOnly Day), long> _counters = new();
    private DateOnly _sweptDay;

    public ValueTask<long> GetUsedTokensAsync(string tenantId, DateOnly day, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(_counters.TryGetValue((tenantId, day), out var used) ? used : 0);

    public ValueTask<long> AddTokensAsync(string tenantId, DateOnly day, long tokens, CancellationToken cancellationToken = default)
    {
        var total = _counters.AddOrUpdate((tenantId, day), tokens, (_, current) => current + tokens);

        if (day > _sweptDay)
        {
            _sweptDay = day;
            foreach (var key in _counters.Keys)
            {
                if (key.Day < day)
                {
                    _counters.TryRemove(key, out _);
                }
            }
        }

        return ValueTask.FromResult(total);
    }
}
