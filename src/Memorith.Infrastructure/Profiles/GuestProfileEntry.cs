using System.Text.Json;
using System.Text.Json.Serialization;
using Memorith.Core.Recommendations;
using Memorith.Core.Tenancy;
using Pgvector;

namespace Memorith.Infrastructure.Profiles;

/// <summary>
/// One <c>guest_profile</c> row (architecture §4.5): the only per-guest recommendation state kept long-term
/// (ADR-0011). Written by <see cref="GuestProfileBuilder"/>, read as <see cref="GuestProfile"/> through
/// <see cref="IGuestProfileStore"/>.
/// </summary>
/// <remarks>
/// The embedding is a <c>halfvec(512)</c> (half precision, 1 KB) through Pgvector's <see cref="HalfVector"/>; Core
/// never sees Pgvector types, so the store converts to <see cref="ReadOnlyMemory{T}"/> of floats.
/// </remarks>
public sealed class GuestProfileEntry : ITenantOwned
{
    public GuestProfileEntry(Guid tenantId, Guid guestId, DateTimeOffset createdAt)
    {
        TenantId = tenantId;
        GuestId = guestId;
        CreatedAt = createdAt;
        UpdatedAt = createdAt;
    }

    public Guid TenantId { get; private set; }

    public Guid GuestId { get; private set; }

    /// <summary>The embedding of the profile text (the <c>Embedding</c> role), or null until one was computed.</summary>
    public HalfVector? ProfileEmbedding { get; private set; }

    /// <summary>The Embedding role's model that produced <see cref="ProfileEmbedding"/>; a model change re-embeds.</summary>
    public string? EmbeddingModel { get; private set; }

    /// <summary>SHA-256 of the profile text <see cref="ProfileEmbedding"/> was computed from.</summary>
    public string? ProfileTextHash { get; private set; }

    /// <summary>The <see cref="ProfileFilters"/> as JSON (<c>jsonb</c>).</summary>
    public string Filters { get; private set; } = "{}";

    /// <summary>The top affinities as a JSON array (<c>jsonb</c>).</summary>
    public string TopAffinities { get; private set; } = "[]";

    /// <summary>Identifies this profile version (embedded text, filters, affinities); see <see cref="GuestProfileComposer.ProfileHash"/>.</summary>
    public string ProfileHash { get; private set; } = string.Empty;

    /// <summary>
    /// Set when the embedding could not be refreshed (AI budget used up): the profile embedding timer publishes
    /// <c>GuestProfileRefreshDue</c> at this time. Null when the embedding matches the current text.
    /// </summary>
    public DateTimeOffset? EmbeddingDueAt { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Replaces the embedding with one of the text hashed <paramref name="textHash"/>.</summary>
    public void SetEmbedding(ReadOnlyMemory<float> embedding, string model, string textHash)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(textHash);
        var half = new Half[embedding.Length];
        var span = embedding.Span;
        for (var i = 0; i < half.Length; i++)
        {
            half[i] = (Half)span[i];
        }

        ProfileEmbedding = new HalfVector(half);
        EmbeddingModel = model;
        ProfileTextHash = textHash;
    }

    /// <summary>Drops the embedding (the profile text became empty).</summary>
    public void ClearEmbedding()
    {
        ProfileEmbedding = null;
        EmbeddingModel = null;
        ProfileTextHash = null;
    }

    /// <summary>Writes the structured parts and the version hash.</summary>
    public void SetContent(ProfileFilters filters, IReadOnlyList<Affinity> affinities, string profileHash, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(filters);
        ArgumentNullException.ThrowIfNull(affinities);
        ArgumentException.ThrowIfNullOrWhiteSpace(profileHash);
        Filters = GuestProfileJson.Serialize(filters);
        TopAffinities = GuestProfileJson.Serialize(affinities);
        ProfileHash = profileHash;
        UpdatedAt = at;
    }

    /// <summary>Schedules (or clears, with null) the deferred embedding retry.</summary>
    public void DeferEmbedding(DateTimeOffset? dueAt) => EmbeddingDueAt = dueAt;

    /// <summary>The engine's view of this row.</summary>
    public GuestProfile ToProfile()
    {
        ReadOnlyMemory<float> embedding = ReadOnlyMemory<float>.Empty;
        if (ProfileEmbedding is { } vector)
        {
            var half = vector.Memory.Span;
            var floats = new float[half.Length];
            for (var i = 0; i < floats.Length; i++)
            {
                floats[i] = (float)half[i];
            }

            embedding = floats;
        }

        return new GuestProfile
        {
            GuestId = GuestId,
            Embedding = embedding,
            Filters = GuestProfileJson.DeserializeFilters(Filters),
            TopAffinities = GuestProfileJson.DeserializeAffinities(TopAffinities),
            ProfileHash = ProfileHash,
            UpdatedAt = UpdatedAt,
        };
    }
}

/// <summary>The JSON shapes of <c>guest_profile.filters</c> and <c>top_affinities</c> (camelCase, enums as camelCase strings).</summary>
internal static class GuestProfileJson
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static string Serialize(ProfileFilters filters) => JsonSerializer.Serialize(new FiltersDocument(
        [.. filters.Exclusions], filters.Budget, [.. filters.Sizes], [.. filters.AlreadyBought],
        filters.Rules.Count == 0 ? null : [.. filters.Rules]), Options);

    public static string Serialize(IReadOnlyList<Affinity> affinities) => JsonSerializer.Serialize(affinities, Options);

    public static ProfileFilters DeserializeFilters(string json)
    {
        var document = JsonSerializer.Deserialize<FiltersDocument>(json, Options);
        return document is null
            ? ProfileFilters.None
            : new ProfileFilters
            {
                Exclusions = document.Exclusions ?? [],
                Budget = document.Budget,
                Sizes = document.Sizes ?? [],
                AlreadyBought = document.AlreadyBought ?? [],
                Rules = document.Rules ?? [],
            };
    }

    public static IReadOnlyList<Affinity> DeserializeAffinities(string json) =>
        JsonSerializer.Deserialize<List<Affinity>>(json, Options) ?? [];

    private sealed record FiltersDocument(
        List<Exclusion>? Exclusions,
        Budget? Budget,
        List<SizePreference>? Sizes,
        List<string>? AlreadyBought,
        List<ProfileRule>? Rules = null);
}
