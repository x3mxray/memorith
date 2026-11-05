using Memorith.Core.Tenancy;

namespace Memorith.Core.Catalog;

/// <summary>
/// The vector of one product (<c>product_embedding</c>, one row per product). It records the model and the
/// hash of the text it was computed from, so the sync re-embeds a product only when its embedding text or the
/// <c>Embedding</c> role's model changes.
/// </summary>
public sealed class ProductEmbedding : ITenantOwned
{
    /// <summary>Size of <see cref="Embedding"/>; the <c>Embedding</c> role always produces vectors of this size.</summary>
    public const int EmbeddingDimensions = 512;

    public ProductEmbedding(Guid productId, Guid tenantId, string model, ReadOnlyMemory<float> embedding, string textHash, DateTimeOffset now)
    {
        if (productId == Guid.Empty)
        {
            throw new ArgumentException("Product id must not be empty.", nameof(productId));
        }

        ProductId = productId;
        TenantId = tenantId;
        CreatedAt = now;
        Model = null!;
        TextHash = null!;
        Update(model, embedding, textHash, now);
    }

    // For EF Core.
    private ProductEmbedding()
    {
        Model = null!;
        TextHash = null!;
    }

    public Guid ProductId { get; private set; }

    public Guid TenantId { get; private set; }

    /// <summary>The model id the vector came from (<c>Ai:Roles:Embedding:Model</c>).</summary>
    public string Model { get; private set; }

    public int Dims { get; private set; }

    public ReadOnlyMemory<float> Embedding { get; private set; }

    /// <summary>SHA-256 of the embedding text (<see cref="ProductEmbeddingText.Hash"/>).</summary>
    public string TextHash { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Whether this vector is still valid for a text with <paramref name="textHash"/> embedded by <paramref name="model"/>.</summary>
    public bool IsCurrent(string model, string textHash) =>
        string.Equals(Model, model, StringComparison.Ordinal)
        && string.Equals(TextHash, textHash, StringComparison.Ordinal)
        && Dims == EmbeddingDimensions;

    public void Update(string model, ReadOnlyMemory<float> embedding, string textHash, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(textHash);
        if (embedding.Length != EmbeddingDimensions)
        {
            throw new ArgumentException(
                $"A product embedding must have {EmbeddingDimensions} dimensions, not {embedding.Length}.", nameof(embedding));
        }

        Model = model;
        Dims = embedding.Length;
        Embedding = embedding;
        TextHash = textHash;
        UpdatedAt = now;
    }
}
