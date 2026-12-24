using Memorith.Core.Tenancy;

namespace Memorith.Core.Access;

/// <summary>
/// A machine caller of the public API (a site head, an assistant, a Personalize Connection). It belongs to
/// exactly one tenant, and every request made with its key runs for that tenant: the tenant is never taken
/// from the request. Only the SHA-256 hash of the key is stored (<see cref="ApiKeys"/>).
/// </summary>
public sealed class ApiClient : ITenantOwned
{
    public ApiClient(Guid id, Guid tenantId, string name, byte[] keyHash, string keyPrefix, IEnumerable<string> scopes, DateTimeOffset createdAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(keyHash);
        ArgumentException.ThrowIfNullOrWhiteSpace(keyPrefix);
        ArgumentNullException.ThrowIfNull(scopes);
        if (keyHash.Length != ApiKeys.HashLength)
        {
            throw new ArgumentException($"The key hash must be {ApiKeys.HashLength} bytes (SHA-256).", nameof(keyHash));
        }

        var scopeList = scopes.Distinct(StringComparer.Ordinal).ToArray();
        foreach (var scope in scopeList)
        {
            if (!ApiScopes.IsKnown(scope))
            {
                throw new ArgumentException($"Unknown scope '{scope}'. Known scopes: {string.Join(", ", ApiScopes.All)}.", nameof(scopes));
            }
        }

        Id = id;
        TenantId = tenantId;
        Name = name;
        KeyHash = keyHash;
        KeyPrefix = keyPrefix;
        Scopes = scopeList;
        CreatedAt = createdAt;
    }

    // For EF Core materialization.
    private ApiClient()
    {
        Name = KeyPrefix = string.Empty;
        KeyHash = [];
        Scopes = [];
    }

    public Guid Id { get; private set; }

    public Guid TenantId { get; private set; }

    /// <summary>Human-readable name, e.g. <c>storefront-head</c>.</summary>
    public string Name { get; private set; }

    /// <summary>SHA-256 of the key (<see cref="ApiKeys.Hash"/>). The key itself is shown once, at creation.</summary>
    public byte[] KeyHash { get; private set; }

    /// <summary>The first characters of the key, kept so staff can tell keys apart. Not secret, not used for lookup.</summary>
    public string KeyPrefix { get; private set; }

    /// <summary>What the key may do (<see cref="ApiScopes"/>).</summary>
    public IReadOnlyList<string> Scopes { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>Set when the key was revoked; a revoked key authenticates nothing.</summary>
    public DateTimeOffset? RevokedAt { get; private set; }

    public bool IsActive => RevokedAt is null;

    public bool HasScope(string scope) => Scopes.Contains(scope, StringComparer.Ordinal);

    public void Revoke(DateTimeOffset at) => RevokedAt ??= at;
}

/// <summary>The permissions an <see cref="ApiClient"/> can hold.</summary>
public static class ApiScopes
{
    /// <summary><c>POST /v1/events</c>.</summary>
    public const string EventsWrite = "events:write";

    /// <summary><c>GET /v1/guests/{guestRef}/facts</c> and <c>POST /v1/guests/{guestRef}/search</c>.</summary>
    public const string MemoryRead = "memory:read";

    /// <summary><c>POST</c> and <c>DELETE /v1/guests/{guestRef}/facts</c>.</summary>
    public const string MemoryWrite = "memory:write";

    /// <summary><c>GET /v1/recommendations/{guestRef}</c> (the Sitecore Personalize Connection, the head).</summary>
    public const string RecommendationsRead = "recommendations:read";

    /// <summary><c>POST /v1/assistant/{guestRef}/turns</c> (the head's chat route).</summary>
    public const string AssistantWrite = "assistant:write";

    /// <summary>
    /// <c>POST /v1/ask</c> (the head's "ask the site" route). A write scope, like the assistant's: every question is a
    /// model call billed to the tenant, and with a guest and consent the question is stored as a CHAT signal.
    /// </summary>
    public const string AskWrite = "ask:write";

    /// <summary>
    /// <c>POST /v1/guests/{guestRef}/erase</c> and <c>GET /v1/erasures/{erasureId}</c> (GDPR erasure, T5.1): for a
    /// data-subject-request process or the demo reset script, never for a site head. Not in <see cref="Default"/>: a key
    /// gets it only when it is asked for by name.
    /// </summary>
    public const string GuestsErase = "guests:erase";

    /// <summary>
    /// <c>GET /v1/insights/segments</c> and <c>GET /v1/insights/trend</c> (T4d.9): guest counts per trait value, never a
    /// guest or a fact, for the Memorith MCP server and marketing tooling.
    /// </summary>
    public const string InsightsRead = "insights:read";

    public static IReadOnlyList<string> All { get; } = [EventsWrite, MemoryRead, MemoryWrite, RecommendationsRead, AssistantWrite, AskWrite, GuestsErase, InsightsRead];

    /// <summary>The scopes a new key gets when none are named: every scope except <see cref="GuestsErase"/>.</summary>
    public static IReadOnlyList<string> Default { get; } = [.. All.Where(s => s != GuestsErase)];

    public static bool IsKnown(string scope) => All.Contains(scope, StringComparer.Ordinal);
}

/// <summary>Finds API clients by key, across tenants (the tenant is what the key resolves to).</summary>
public interface IApiClientStore
{
    /// <summary>The active (not revoked) client whose key hashes to <paramref name="keyHash"/>, or null.</summary>
    Task<ApiClient?> FindActiveByKeyHashAsync(byte[] keyHash, CancellationToken cancellationToken = default);
}
