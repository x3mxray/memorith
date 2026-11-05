namespace Memorith.Core.Ai;

/// <summary>
/// Thrown before a model call when the tenant has used up its daily token budget
/// (<c>Ai:Budget:DailyTokenLimitPerTenant</c>). Extraction should pause and leave its work queued;
/// recommendations should continue without the LLM.
/// </summary>
public sealed class BudgetExceededException : Exception
{
    public BudgetExceededException(string tenantId, DateOnly day, long usedTokens, long dailyLimit)
        : base($"Tenant '{tenantId}' has used {usedTokens:N0} of its {dailyLimit:N0} daily AI tokens for {day:yyyy-MM-dd} (UTC).")
    {
        TenantId = tenantId;
        Day = day;
        UsedTokens = usedTokens;
        DailyLimit = dailyLimit;
    }

    public BudgetExceededException()
        : this(string.Empty, default, 0, 0)
    {
    }

    public BudgetExceededException(string message)
        : base(message)
    {
        TenantId = string.Empty;
    }

    public BudgetExceededException(string message, Exception innerException)
        : base(message, innerException)
    {
        TenantId = string.Empty;
    }

    public string TenantId { get; }

    /// <summary>The UTC day the budget applies to.</summary>
    public DateOnly Day { get; }

    public long UsedTokens { get; }

    public long DailyLimit { get; }
}

/// <summary>The <c>Ai</c> configuration is missing or invalid for the requested role or provider.</summary>
public sealed class AiConfigurationException : Exception
{
    public AiConfigurationException()
    {
    }

    public AiConfigurationException(string message)
        : base(message)
    {
    }

    public AiConfigurationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
