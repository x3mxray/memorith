using System.Globalization;
using Memorith.Core.Ai;
using Memorith.Core.Memory;

namespace Memorith.Infrastructure.Memory;

/// <summary>
/// Embeds fact texts and search queries through the <see cref="AiRole.Embedding"/> role, billed to the tenant.
/// The role's defaults set the dimensions (<see cref="MemoryFact.EmbeddingDimensions"/>).
/// </summary>
public sealed class FactEmbedder(IAiRoleResolver roles)
{
    /// <exception cref="BudgetExceededException">The tenant's daily AI budget is used up.</exception>
    /// <exception cref="AiConfigurationException">The Embedding role is not configured.</exception>
    public async Task<ReadOnlyMemory<float>> EmbedAsync(Guid tenantId, string text, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        using var _ = AiCallContext.Begin(tenantId.ToString("D", CultureInfo.InvariantCulture));
        var generated = await roles.GetEmbeddingGenerator(AiRole.Embedding)
            .GenerateAsync([text], cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var vector = generated[0].Vector;
        if (vector.Length != MemoryFact.EmbeddingDimensions)
        {
            throw new AiConfigurationException(
                $"The Embedding role returned {vector.Length} dimensions; facts need {MemoryFact.EmbeddingDimensions} (set Ai:Roles:Embedding:Dimensions).");
        }

        return vector;
    }
}
