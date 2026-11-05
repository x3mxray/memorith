using Memorith.Core.Ai;
using Microsoft.Extensions.Options;

namespace Memorith.Infrastructure.Ai;

/// <summary>
/// Validates the <c>Ai</c> section at startup. API keys are deliberately not checked here, so a process
/// that never calls a model starts without one; a missing key fails when the role is first resolved.
/// </summary>
internal sealed class AiOptionsValidator : IValidateOptions<AiOptions>
{
    public ValidateOptionsResult Validate(string? name, AiOptions options)
    {
        var errors = new List<string>();

        foreach (var (providerName, provider) in options.Providers)
        {
            if (!AiProviderTypes.All.Contains(provider.Type, StringComparer.OrdinalIgnoreCase))
            {
                errors.Add(OpenAIClientFactory.UnknownProviderType(providerName, provider.Type).Message);
            }
            else if (string.Equals(provider.Type, AiProviderTypes.OpenAICompatible, StringComparison.OrdinalIgnoreCase) && provider.Endpoint is null)
            {
                errors.Add($"AI provider '{providerName}' of type OpenAICompatible needs 'Ai:Providers:{providerName}:Endpoint'.");
            }
        }

        foreach (var (roleName, role) in options.Roles)
        {
            var prefix = $"Ai:Roles:{roleName}";
            if (!AiRoleResolver.TryParseRole(roleName, out _))
            {
                errors.Add($"{prefix}: unknown AI role '{roleName}'. Known roles: {string.Join(", ", Enum.GetNames<AiRole>())}.");
            }

            if (string.IsNullOrWhiteSpace(role.Provider))
            {
                errors.Add($"{prefix}:Provider is required.");
            }
            else if (!options.Providers.ContainsKey(role.Provider))
            {
                errors.Add($"{prefix}:Provider '{role.Provider}' is not defined in Ai:Providers.");
            }

            if (string.IsNullOrWhiteSpace(role.Model))
            {
                errors.Add($"{prefix}:Model is required.");
            }

            if (!AiReasoningEffort.IsValid(role.ReasoningEffort))
            {
                errors.Add($"{prefix}:ReasoningEffort '{role.ReasoningEffort}' is not one of: {string.Join(", ", AiReasoningEffort.ValidValues)}.");
            }

            if (role.MaxOutputTokens is <= 0)
            {
                errors.Add($"{prefix}:MaxOutputTokens must be positive.");
            }

            if (role.Dimensions is <= 0)
            {
                errors.Add($"{prefix}:Dimensions must be positive.");
            }
        }

        foreach (var (model, price) in options.Pricing)
        {
            if (price.InputPerMillion < 0 || price.CachedInputPerMillion < 0 || price.OutputPerMillion < 0)
            {
                errors.Add($"Ai:Pricing:{model}: prices must not be negative.");
            }
        }

        if (options.Resilience.MaxRetryAttempts < 0 || options.Resilience.BaseDelay < TimeSpan.Zero || options.Resilience.AttemptTimeout < TimeSpan.Zero)
        {
            errors.Add("Ai:Resilience: values must not be negative.");
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
