using System.Security.Claims;
using System.Threading.RateLimiting;
using Memorith.Api.Authentication;

namespace Memorith.Api.RateLimiting;

/// <summary>
/// <c>RateLimiting:Events</c>: a token bucket per API client, per pod (architecture §13). With N pods the
/// cluster-wide limit is about N times this. A shared limit (through Valkey) can replace it later.
/// </summary>
public sealed class TokenBucketSettings
{
    /// <summary>Burst size: requests a client can make at once.</summary>
    public int TokenLimit { get; set; } = 200;

    /// <summary>Requests added back every <see cref="ReplenishmentPeriod"/>.</summary>
    public int TokensPerPeriod { get; set; } = 100;

    public TimeSpan ReplenishmentPeriod { get; set; } = TimeSpan.FromSeconds(1);
}

public static class ApiRateLimiting
{
    public const string SectionName = "RateLimiting";

    /// <summary>The policy on <c>POST /v1/events</c>.</summary>
    public const string EventsPolicy = "events";

    /// <summary>The policy on <c>GET /v1/recommendations/{guestRef}</c> (<c>RateLimiting:Recommendations</c>).</summary>
    public const string RecommendationsPolicy = "recommendations";

    /// <summary>The policy on <c>POST /v1/assistant/{guestRef}/turns</c> (<c>RateLimiting:Assistant</c>): every turn is a model call.</summary>
    public const string AssistantPolicy = "assistant";

    /// <summary>The policy on <c>POST /v1/ask</c> (<c>RateLimiting:Ask</c>): every question is a model call.</summary>
    public const string AskPolicy = "ask";

    public static IServiceCollection AddMemorithRateLimiting(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var events = Read(configuration, "Events", new TokenBucketSettings());
        // One call per page view per placement (Personalize decisions, head): a higher default than events.
        var recommendations = Read(configuration, "Recommendations", new TokenBucketSettings { TokenLimit = 1000, TokensPerPeriod = 500 });
        // Every turn is a model call billed to the tenant, and one head client carries all its visitors' chats.
        var assistant = Read(configuration, "Assistant", new TokenBucketSettings { TokenLimit = 50, TokensPerPeriod = 10 });
        var ask = Read(configuration, "Ask", new TokenBucketSettings { TokenLimit = 50, TokensPerPeriod = 10 });

        return services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy(EventsPolicy, context => PerClient(context, events));
            options.AddPolicy(RecommendationsPolicy, context => PerClient(context, recommendations));
            options.AddPolicy(AssistantPolicy, context => PerClient(context, assistant));
            options.AddPolicy(AskPolicy, context => PerClient(context, ask));
        });
    }

    private static TokenBucketSettings Read(IConfiguration configuration, string name, TokenBucketSettings defaults)
    {
        var section = configuration.GetSection($"{SectionName}:{name}");
        section.Bind(defaults);
        if (defaults.TokenLimit < 1 || defaults.TokensPerPeriod < 1 || defaults.ReplenishmentPeriod <= TimeSpan.Zero)
        {
            throw new InvalidOperationException($"{SectionName}:{name} needs TokenLimit, TokensPerPeriod and ReplenishmentPeriod above zero.");
        }

        return defaults;
    }

    // Runs after authentication: callers are limited per API client.
    private static RateLimitPartition<string> PerClient(HttpContext context, TokenBucketSettings settings) =>
        RateLimitPartition.GetTokenBucketLimiter(
            context.User.FindFirstValue(ApiKeyDefaults.ClientClaim) ?? "anonymous",
            _ => new TokenBucketRateLimiterOptions
            {
                TokenLimit = settings.TokenLimit,
                TokensPerPeriod = settings.TokensPerPeriod,
                ReplenishmentPeriod = settings.ReplenishmentPeriod,
                QueueLimit = 0,
                AutoReplenishment = true,
            });
}
