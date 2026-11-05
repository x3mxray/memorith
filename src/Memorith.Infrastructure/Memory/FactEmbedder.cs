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
        return (await EmbedManyAsync(tenantId, [text], cancellationToken).ConfigureAwait(false))[0];
    }

    /// <summary>Embeds several texts in one call, in order.</summary>
    /// <exception cref="BudgetExceededException">The tenant's daily AI budget is used up.</exception>
    /// <exception cref="AiConfigurationException">The Embedding role is not configured.</exception>
    public async Task<IReadOnlyList<ReadOnlyMemory<float>>> EmbedManyAsync(Guid tenantId, IReadOnlyList<string> texts, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(texts);
        if (texts.Count == 0)
        {
            return [];
        }

        using var _ = AiCallContext.Begin(tenantId.ToString("D", CultureInfo.InvariantCulture));
        var generated = await roles.GetEmbeddingGenerator(AiRole.Embedding)
            .GenerateAsync(texts, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (generated.Count != texts.Count)
        {
            throw new InvalidOperationException($"The Embedding role returned {generated.Count} vectors for {texts.Count} texts.");
        }

        var vectors = new List<ReadOnlyMemory<float>>(generated.Count);
        foreach (var embedding in generated)
        {
            var vector = embedding.Vector;
            if (vector.Length != MemoryFact.EmbeddingDimensions)
            {
                throw new AiConfigurationException(
                    $"The Embedding role returned {vector.Length} dimensions; facts need {MemoryFact.EmbeddingDimensions} (set Ai:Roles:Embedding:Dimensions).");
            }

            vectors.Add(vector);
        }

        return vectors;
    }
}
