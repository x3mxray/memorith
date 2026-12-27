namespace Memorith.Infrastructure.Ai;

/// <summary>The <c>Ai</c> configuration section (architecture document §8).</summary>
public sealed class AiOptions
{
    public const string SectionName = "Ai";

    /// <summary>Named providers, e.g. <c>openai</c>, <c>local</c>.</summary>
    public Dictionary<string, AiProviderOptions> Providers { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Role name (see <c>AiRole</c>) to provider and model.</summary>
    public Dictionary<string, AiRoleOptions> Roles { get; } = new(StringComparer.OrdinalIgnoreCase);

    public AiBudgetOptions Budget { get; } = new();

    /// <summary>
    /// USD per 1M tokens by model id, used for the <c>memorith.ai.cost_usd</c> metric.
    /// Starts with <see cref="AiPricingDefaults"/>; entries in configuration add to or replace them.
    /// </summary>
    public Dictionary<string, AiModelPrice> Pricing { get; } = AiPricingDefaults.Create();

    public AiResilienceOptions Resilience { get; } = new();
}

/// <summary>Supported provider types.</summary>
public static class AiProviderTypes
{
    public const string OpenAI = "OpenAI";
    public const string Ollama = "Ollama";
    public const string OpenAICompatible = "OpenAICompatible";

    public static readonly IReadOnlyList<string> All = [OpenAI, Ollama, OpenAICompatible];
}

/// <summary>One entry of <c>Ai:Providers</c>.</summary>
public sealed class AiProviderOptions
{
    /// <summary><c>OpenAI</c>, <c>Ollama</c> or <c>OpenAICompatible</c>.</summary>
    public string Type { get; set; } = string.Empty;

    /// <summary>
    /// Base URL. Optional for OpenAI (defaults to api.openai.com), defaults to
    /// <c>http://localhost:11434</c> for Ollama, required for OpenAICompatible.
    /// </summary>
    public Uri? Endpoint { get; set; }

    /// <summary>Secret: set it with user-secrets or an environment variable, never in appsettings.</summary>
    public string? ApiKey { get; set; }
}

/// <summary>One entry of <c>Ai:Roles</c>.</summary>
public sealed class AiRoleOptions
{
    /// <summary>Name of an entry in <c>Ai:Providers</c>.</summary>
    public string Provider { get; set; } = string.Empty;

    public string Model { get; set; } = string.Empty;

    /// <summary>
    /// <c>minimal</c>, <c>none</c>, <c>low</c>, <c>medium</c>, <c>high</c> or <c>xhigh</c>; empty uses the
    /// provider default. The gpt-5 family must run with <c>minimal</c> (reasoning is billed as output).
    /// </summary>
    public string? ReasoningEffort { get; set; }

    /// <summary>Hard cap on output tokens (reasoning included) for chat roles.</summary>
    public int? MaxOutputTokens { get; set; }

    /// <summary>Embedding dimensions (e.g. 512 for text-embedding-3-small).</summary>
    public int? Dimensions { get; set; }

    /// <summary>Recommendation slots that use this role (Rerank is opt-in per slot).</summary>
    public List<string> EnabledSlots { get; } = [];
}

/// <summary><c>Ai:Budget</c>.</summary>
public sealed class AiBudgetOptions
{
    /// <summary>Daily (UTC) token limit per tenant across all roles. 0 or less means unlimited.</summary>
    public long DailyTokenLimitPerTenant { get; set; } = 5_000_000;
}

/// <summary><c>Ai:Resilience</c>: retry and timeout around every model call.</summary>
public sealed class AiResilienceOptions
{
    /// <summary>Timeout for one attempt.</summary>
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Retries after the first attempt, for transient failures (429, 5xx, timeouts).</summary>
    public int MaxRetryAttempts { get; set; } = 3;

    /// <summary>Base delay for exponential backoff with jitter.</summary>
    public TimeSpan BaseDelay { get; set; } = TimeSpan.FromSeconds(1);
}

/// <summary>Price of one model in USD per 1M tokens.</summary>
public sealed class AiModelPrice
{
    public decimal InputPerMillion { get; set; }

    /// <summary>Price for input tokens served from the provider's prompt cache.</summary>
    public decimal CachedInputPerMillion { get; set; }

    public decimal OutputPerMillion { get; set; }
}

/// <summary>
/// INDICATIVE list prices (USD per 1M tokens) from docs/llm-cost-analysis.md §2, used only to
/// estimate cost in telemetry. They are not billing data; override them in <c>Ai:Pricing</c>
/// when the provider's prices change.
/// </summary>
public static class AiPricingDefaults
{
    public static Dictionary<string, AiModelPrice> Create() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["gpt-5-nano"] = new() { InputPerMillion = 0.05m, CachedInputPerMillion = 0.005m, OutputPerMillion = 0.40m },
        ["gpt-5-mini"] = new() { InputPerMillion = 0.25m, CachedInputPerMillion = 0.025m, OutputPerMillion = 2.00m },
        // OpenAI shut down gpt-5-nano and gpt-5-mini on 2026-12-11; these are its listed replacements
        // (standard tier, short context, checked 2026-12-27).
        ["gpt-6-luna"] = new() { InputPerMillion = 0.10m, CachedInputPerMillion = 0.01m, OutputPerMillion = 0.50m },
        ["gpt-6.1-terra"] = new() { InputPerMillion = 1.00m, CachedInputPerMillion = 0.05m, OutputPerMillion = 5.00m },
        ["text-embedding-3-small"] = new() { InputPerMillion = 0.02m, CachedInputPerMillion = 0.02m, OutputPerMillion = 0m },
    };
}
