using Memorith.Core.Tenancy;

namespace Memorith.Core.Memory;

/// <summary>
/// Provenance for one change to a <see cref="MemoryFact"/>: what changed, the fact before and after, who
/// decided it (model + prompt version, or a system job) and which signals were the evidence. Written in the
/// same transaction as the change. Append-only.
/// </summary>
public sealed class FactAudit : ITenantOwned
{
    private List<Guid> _signalIds;

    // For materialization: persistence sets the fields directly.
    private FactAudit()
    {
        Actor = string.Empty;
        _signalIds = [];
    }

    public FactAudit(
        Guid id,
        Guid tenantId,
        Guid guestId,
        Guid factId,
        FactAuditAction action,
        string? before,
        string? after,
        string actor,
        IReadOnlyCollection<Guid> signalIds,
        DateTimeOffset at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        ArgumentNullException.ThrowIfNull(signalIds);
        if (tenantId == Guid.Empty || guestId == Guid.Empty || factId == Guid.Empty)
        {
            throw new ArgumentException("An audit row needs a tenant, a guest and a fact.");
        }

        Id = id;
        TenantId = tenantId;
        GuestId = guestId;
        FactId = factId;
        Action = action;
        Before = before;
        After = after;
        Actor = actor;
        _signalIds = [.. signalIds];
        At = at;
    }

    public Guid Id { get; private set; }

    public Guid TenantId { get; private set; }

    /// <summary>The fact's guest, so erasure can find every audit row of a guest without a join.</summary>
    public Guid GuestId { get; private set; }

    public Guid FactId { get; private set; }

    public FactAuditAction Action { get; private set; }

    /// <summary>Snapshot (<see cref="MemoryFact.ToSnapshotJson"/>) before the change; null for an ADD.</summary>
    public string? Before { get; private set; }

    /// <summary>Snapshot after the change.</summary>
    public string? After { get; private set; }

    /// <summary>Who made the change, built with <see cref="FactActors"/>: <c>{model}/{prompt version}</c>, <c>system/{job}</c>, <c>api/{client}</c> or <c>admin/{staff user}</c>.</summary>
    public string Actor { get; private set; }

    /// <summary>The signals that were the evidence for the change (empty for system jobs).</summary>
    public IReadOnlyList<Guid> SignalIds => _signalIds;

    public DateTimeOffset At { get; private set; }

    /// <summary>An audit row for a change already applied to <paramref name="fact"/>; <c>After</c> is its current snapshot.</summary>
    public static FactAudit For(
        MemoryFact fact,
        FactAuditAction action,
        string? before,
        string actor,
        IReadOnlyCollection<Guid> signalIds,
        DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(fact);
        return new FactAudit(
            Guid.CreateVersion7(at), fact.TenantId, fact.GuestId, fact.Id, action, before, fact.ToSnapshotJson(), actor, signalIds, at);
    }
}

/// <summary>Builds <see cref="FactAudit.Actor"/> values.</summary>
public static class FactActors
{
    /// <summary>A change decided by a model with a prompt, e.g. <c>gpt-5-nano/extraction.v1</c>.</summary>
    public static string Model(string modelId, string promptVersion)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        ArgumentException.ThrowIfNullOrWhiteSpace(promptVersion);
        return $"{modelId}/{promptVersion}";
    }

    /// <summary>A change made by a system job or rule, e.g. <c>system/fact-expiry</c>.</summary>
    public static string System(string job)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(job);
        return $"system/{job}";
    }

    /// <summary>
    /// A change made through the Memory API by an API client, e.g. <c>api/storefront-assistant</c>. Long client
    /// names are cut so the actor fits its column (128 characters).
    /// </summary>
    public static string Api(string clientName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientName);
        const string prefix = "api/";
        const int maxLength = 128;
        var name = clientName.Trim();
        return prefix + (name.Length > maxLength - prefix.Length ? name[..(maxLength - prefix.Length)] : name);
    }

    /// <summary>
    /// A change made by a staff member in Memorith Admin, e.g. <c>admin/jane</c>. Long user names are cut so the actor
    /// fits its column (128 characters).
    /// </summary>
    public static string Admin(string userName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userName);
        const string prefix = "admin/";
        const int maxLength = 128;
        var name = userName.Trim();
        return prefix + (name.Length > maxLength - prefix.Length ? name[..(maxLength - prefix.Length)] : name);
    }

    /// <summary>The actor of the expiry job.</summary>
    public static readonly string FactExpiry = System("fact-expiry");

    /// <summary>The actor of an identity merge, which carries a merged guest's facts over to the guest it was merged into.</summary>
    public static readonly string IdentityMerge = System("identity-merge");
}
