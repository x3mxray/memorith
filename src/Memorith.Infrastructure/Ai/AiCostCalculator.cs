using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace Memorith.Infrastructure.Ai;

/// <summary>Estimates the USD cost of a model call from its token usage and the <c>Ai:Pricing</c> table.</summary>
public sealed class AiCostCalculator(IOptions<AiOptions> options)
{
    private const decimal OneMillion = 1_000_000m;

    private readonly Dictionary<string, AiModelPrice> _pricing = options.Value.Pricing;

    /// <summary>
    /// Returns the estimated cost, or <see langword="null"/> when the model has no price entry.
    /// Cached input tokens are part of <see cref="UsageDetails.InputTokenCount"/> and are billed at
    /// the cached rate; output tokens already include reasoning tokens.
    /// </summary>
    public decimal? Estimate(string model, UsageDetails? usage)
    {
        if (usage is null || !_pricing.TryGetValue(model, out var price))
        {
            return null;
        }

        var tokens = AiTokenCounts.From(usage);
        return ((tokens.UncachedInput * price.InputPerMillion)
            + (tokens.CachedInput * price.CachedInputPerMillion)
            + (tokens.Output * price.OutputPerMillion)) / OneMillion;
    }
}

/// <summary>Token counts split the way they are priced.</summary>
internal readonly record struct AiTokenCounts(long UncachedInput, long CachedInput, long Output)
{
    public long Total => UncachedInput + CachedInput + Output;

    public static AiTokenCounts From(UsageDetails usage)
    {
        var input = Math.Max(0, usage.InputTokenCount ?? 0);
        var cached = Math.Clamp(usage.CachedInputTokenCount ?? 0, 0, input);
        var output = Math.Max(0, usage.OutputTokenCount ?? 0);

        // Some providers report only the total.
        if (input == 0 && output == 0 && usage.TotalTokenCount is > 0)
        {
            input = usage.TotalTokenCount.Value;
        }

        return new AiTokenCounts(input - cached, cached, output);
    }
}
