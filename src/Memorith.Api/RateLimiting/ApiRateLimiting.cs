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

    public static IServiceCollection AddMemorithRateLimiting(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var events = configuration.GetSection($"{SectionName}:Events").Get<TokenBucketSettings>() ?? new TokenBucketSettings();
        if (events.TokenLimit < 1 || events.TokensPerPeriod < 1 || events.ReplenishmentPeriod <= TimeSpan.Zero)
        {
            throw new InvalidOperationException($"{SectionName}:Events needs TokenLimit, TokensPerPeriod and ReplenishmentPeriod above zero.");
        }

        return services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy(EventsPolicy, context =>
                RateLimitPartition.GetTokenBucketLimiter(
                    // Runs after authentication: callers are limited per API client.
                    context.User.FindFirstValue(ApiKeyDefaults.ClientClaim) ?? "anonymous",
                    _ => new TokenBucketRateLimiterOptions
                    {
                        TokenLimit = events.TokenLimit,
                        TokensPerPeriod = events.TokensPerPeriod,
                        ReplenishmentPeriod = events.ReplenishmentPeriod,
                        QueueLimit = 0,
                        AutoReplenishment = true,
                    }));
        });
    }
}
