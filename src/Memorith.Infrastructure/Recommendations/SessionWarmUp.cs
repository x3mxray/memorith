using Memorith.Core.Messages;
using Memorith.Core.Recommendations;
using Memorith.Core.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Memorith.Infrastructure.Recommendations;

/// <summary>
/// The Recommendation role's session warm-up (architecture §5.2, ADR-0011): on <see cref="SessionStarted"/>, loads the
/// guest's profile and makes sure the session cache holds a list for every configured slot. A slot with a fresh
/// entry is left alone (and its sliding TTL renewed when due); a guest without a profile gets nothing (the read path
/// serves popular items to such guests without the cache). No LLM unless a slot opts in to the rerank (T3.6).
/// </summary>
/// <remarks>
/// Singleton. The profile is read in its own DI scope rather than through the handler's
/// <c>MemorithDbContext</c>, so Wolverine does not wrap the warm-up in a database transaction (it writes only to
/// the cache).
/// </remarks>
public sealed class SessionWarmUp(
    IServiceScopeFactory scopes,
    RecommendationSessionCache sessions,
    IOptionsMonitor<RecommendationSessionOptions> options,
    RecommendationServingTelemetry telemetry)
{
    public async Task WarmUpAsync(SessionStarted message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        using var activity = RecommendationServingTelemetry.ActivitySource.StartActivity(RecommendationServingTelemetry.WarmUpSpan);
        activity?.SetTag(RecommendationServingTelemetry.TenantTag, message.TenantId.ToString("D"));
        activity?.SetTag(RecommendationServingTelemetry.GuestTag, message.GuestId);

        GuestProfile? profile;
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            scope.ServiceProvider.GetRequiredService<TenantContext>().SetTenant(message.TenantId);
            profile = await scope.ServiceProvider.GetRequiredService<IGuestProfileStore>()
                .GetAsync(message.TenantId, message.GuestId, cancellationToken)
                .ConfigureAwait(false);
        }

        var slots = options.CurrentValue.EffectiveSlots;
        if (profile is null)
        {
            telemetry.WarmUp("no_profile", slots.Count);
            activity?.SetTag("memorith.recommendations.warmup.outcome", "no_profile");
            return;
        }

        int computed = 0, fresh = 0, degraded = 0;
        foreach (var configured in slots)
        {
            if (!RecommendationSlots.TryNormalize(configured, out var slot))
            {
                continue; // Rejected by options validation at start; kept safe against reloads.
            }

            var lookup = await sessions.GetOrComputeAsync(message.TenantId, profile, slot, SessionComputeMode.WarmUp, cancellationToken).ConfigureAwait(false);
            switch (lookup.Outcome)
            {
                case SessionLookupOutcome.Hit:
                    fresh++;
                    telemetry.WarmUp("fresh");
                    break;
                case SessionLookupOutcome.Degraded:
                    degraded++;
                    telemetry.WarmUp("degraded");
                    break;
                default:
                    computed++;
                    telemetry.WarmUp("computed");
                    break;
            }
        }

        activity?.SetTag("memorith.recommendations.warmup.outcome", computed > 0 ? "computed" : degraded > 0 ? "degraded" : "fresh");
        activity?.SetTag("memorith.recommendations.warmup.computed", computed);
        activity?.SetTag("memorith.recommendations.warmup.fresh", fresh);
        activity?.SetTag("memorith.recommendations.warmup.degraded", degraded);
    }
}

// The Wolverine handler of the warm-up, registered by AddMemorithSessionWarmUp in Memorith.Workers only. Not named
// "*Handler" (see IngestionHandlers.cs). It takes no MemorithDbContext, so Wolverine opens no transaction for it.
// SessionStarted is a guest message: the warm-up runs in the guest's partition.

/// <summary>Handles <see cref="SessionStarted"/> (Recommendation role): warms the session cache for each slot.</summary>
public static class SessionStartedWarmUp
{
    public static Task HandleAsync(SessionStarted message, SessionWarmUp warmUp, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(warmUp);
        return warmUp.WarmUpAsync(message, cancellationToken);
    }
}
