using System.Text.Json;
using Memorith.Core.Guests;
using Memorith.Core.Memory;
using Memorith.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Memorith.Admin.Guests;

/// <summary>How a guest search ended.</summary>
public enum GuestSearchStatus
{
    Found,
    NotFound,
    UnknownKind,
    InvalidValue,
}

/// <param name="Status">Whether a guest was found, or why not.</param>
/// <param name="GuestId">The guest found; when the reference belongs to a merged guest, the guest it was merged into.</param>
/// <param name="MergedFrom">The guest the reference was linked to, when it was merged into <paramref name="GuestId"/>.</param>
/// <param name="Message">What to tell the staff member when nothing was found.</param>
public sealed record GuestSearchResult(GuestSearchStatus Status, Guid? GuestId = null, Guid? MergedFrom = null, string? Message = null);

/// <summary>
/// The guest explorer's read side (architecture §10.1): finds a guest by an external reference and loads one tab of
/// their data at a time. Read-only, each call in its own scope for the tenant. It never writes the access log: pages
/// load through <c>GuestDataPage</c>, which logs first.
/// </summary>
public sealed class GuestExplorer(IServiceScopeFactory scopes, IIdentityProviders identities) : IMemoryInspectorSource
{
    /// <summary>The search kind for the internal guest id.</summary>
    public const string GuestIdKind = "guest_id";

    public const int MaxTimelineRows = 200;
    public const int MaxProvenanceFacts = 100;
    public const int MaxSignalsPerFact = 20;
    public const int MaxSignalContent = 500;

    public async Task<IReadOnlyList<TenantOption>> TenantsAsync(CancellationToken cancellationToken = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        return await db.Tenants.AsNoTracking()
            .OrderBy(t => t.Name)
            .Select(t => new TenantOption(t.Id, t.Name))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>The kinds a guest can be searched by in the tenant: the built-in kinds, its identity providers, and the guest id.</summary>
    public IReadOnlyList<string> SearchKinds(Guid tenantId) => [.. identities.Get(tenantId).GuestRefKindNames, GuestIdKind];

    /// <summary>
    /// Finds the guest behind <paramref name="value"/> of <paramref name="kind"/>. A hashed provider's value (an email)
    /// is hashed before the lookup, so the plain value never reaches the database. A merged guest resolves to the guest
    /// it was merged into, as in the Memory API.
    /// </summary>
    public async Task<GuestSearchResult> FindAsync(Guid tenantId, string? kind, string? value, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return new GuestSearchResult(GuestSearchStatus.InvalidValue, Message: "Enter a value to search for.");
        }

        await using var scope = TenantScope.Create(scopes, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();

        Guid? linkedGuest;
        if (string.Equals(kind?.Trim(), GuestIdKind, StringComparison.OrdinalIgnoreCase))
        {
            if (!Guid.TryParse(value.Trim(), out var id))
            {
                return new GuestSearchResult(GuestSearchStatus.InvalidValue, Message: "A guest id is a UUID.");
            }

            linkedGuest = await db.Guests.AsNoTracking().Where(g => g.Id == id).Select(g => (Guid?)g.Id)
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            if (!identities.Get(tenantId).TryResolveGuestRefKind(kind, out var identityKind, out var provider))
            {
                return new GuestSearchResult(GuestSearchStatus.UnknownKind, Message: $"'{kind}' is not an identity kind of this tenant.");
            }

            var stored = provider?.StoredValue(value) ?? value.Trim();
            linkedGuest = await db.IdentityLinks.AsNoTracking()
                .Where(l => l.Kind == identityKind && l.Value == stored)
                .Select(l => (Guid?)l.GuestId)
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        }

        if (linkedGuest is not { } guestId)
        {
            return new GuestSearchResult(GuestSearchStatus.NotFound, Message: "No guest with this reference in the tenant.");
        }

        var mergedInto = await db.Guests.AsNoTracking().Where(g => g.Id == guestId).Select(g => g.MergedInto)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return mergedInto is { } target
            ? new GuestSearchResult(GuestSearchStatus.Found, target, MergedFrom: guestId)
            : new GuestSearchResult(GuestSearchStatus.Found, guestId);
    }

    public async Task<string?> TenantNameAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        return await db.Tenants.AsNoTracking().Where(t => t.Id == tenantId).Select(t => t.Name)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Whether the tenant has the guest. Reads no guest data, so it may run before the access is logged.</summary>
    public async Task<bool> ExistsAsync(Guid tenantId, Guid guestId, CancellationToken cancellationToken = default)
    {
        await using var scope = TenantScope.Create(scopes, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        return await db.Guests.AsNoTracking().AnyAsync(g => g.Id == guestId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The guest header, or null when the tenant has no such guest.</summary>
    public async Task<GuestSummary?> GetSummaryAsync(Guid tenantId, Guid guestId, CancellationToken cancellationToken = default)
    {
        await using var scope = TenantScope.Create(scopes, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        var guest = await db.Guests.AsNoTracking().FirstOrDefaultAsync(g => g.Id == guestId, cancellationToken).ConfigureAwait(false);
        if (guest is null)
        {
            return null;
        }

        var links = await db.IdentityLinks.AsNoTracking()
            .Where(l => l.GuestId == guestId)
            .OrderBy(l => l.CreatedAt)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var consents = await db.Consents.AsNoTracking()
            .Where(c => c.GuestId == guestId)
            .OrderBy(c => c.Purpose)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var mergedFrom = await db.Guests.AsNoTracking()
            .Where(g => g.MergedInto == guestId)
            .OrderBy(g => g.CreatedAt)
            .Select(g => g.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var activeFacts = await db.MemoryFacts.AsNoTracking()
            .CountAsync(f => f.GuestId == guestId && f.Status == FactStatus.Active, cancellationToken).ConfigureAwait(false);

        return new GuestSummary(
            guest.Id,
            Display.Name(guest.Status),
            guest.IsSynthetic,
            guest.MergedInto,
            guest.CreatedAt,
            guest.LastSeenAt,
            [.. links.Select(l => new IdentityRow(l.Kind.Name, l.Value, l.CreatedAt))],
            [.. consents.Select(c => new ConsentRow(Display.Name(c.Purpose), c.Granted, c.Source, c.At))],
            mergedFrom,
            activeFacts);
    }

    /// <summary>The Active facts tab, newest first.</summary>
    public async Task<IReadOnlyList<FactRow>> GetActiveFactsAsync(Guid tenantId, Guid guestId, CancellationToken cancellationToken = default)
    {
        await using var scope = TenantScope.Create(scopes, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        var facts = await db.MemoryFacts.AsNoTracking()
            .Where(f => f.GuestId == guestId && f.Status == FactStatus.Active)
            .OrderByDescending(f => f.CreatedAt).ThenByDescending(f => f.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. facts.Select(FactRow.From)];
    }

    /// <summary>The Timeline tab: superseded, expired, erased and rejected facts, and the audit history.</summary>
    public async Task<TimelineView> GetTimelineAsync(Guid tenantId, Guid guestId, CancellationToken cancellationToken = default)
    {
        await using var scope = TenantScope.Create(scopes, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        var past = await db.MemoryFacts.AsNoTracking()
            .Where(f => f.GuestId == guestId && f.Status != FactStatus.Active)
            .OrderByDescending(f => f.UpdatedAt).ThenByDescending(f => f.Id)
            .Take(MaxTimelineRows)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        // fact_audit has a cascading foreign key to memory_fact, so every row has its fact.
        var audit = await (
                from a in db.FactAudits.AsNoTracking()
                join f in db.MemoryFacts.AsNoTracking() on a.FactId equals f.Id
                where a.GuestId == guestId
                orderby a.At descending, a.Id descending
                select new { Audit = a, f.Subject, f.Predicate })
            .Take(MaxTimelineRows)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        return new TimelineView(
            [.. past.Select(FactRow.From)],
            [.. audit.Select(r => new AuditRow(
                r.Audit.At, Display.Name(r.Audit.Action), r.Audit.Actor, r.Audit.FactId, r.Subject, r.Predicate, r.Audit.SignalIds.Count))]);
    }

    /// <summary>The Provenance tab: for each fact (active first, then the newest), its deciders and evidence signals.</summary>
    public async Task<IReadOnlyList<ProvenanceRow>> GetProvenanceAsync(Guid tenantId, Guid guestId, CancellationToken cancellationToken = default)
    {
        await using var scope = TenantScope.Create(scopes, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        var facts = await db.MemoryFacts.AsNoTracking()
            .Where(f => f.GuestId == guestId)
            .OrderBy(f => f.Status == FactStatus.Active ? 0 : 1).ThenByDescending(f => f.CreatedAt)
            .Take(MaxProvenanceFacts)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var factIds = facts.Select(f => f.Id).ToList();
        var audit = await db.FactAudits.AsNoTracking()
            .Where(a => a.GuestId == guestId && factIds.Contains(a.FactId))
            .OrderBy(a => a.At)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var signalIds = audit.SelectMany(a => a.SignalIds).Distinct().ToList();
        var signals = signalIds.Count == 0
            ? []
            : await db.Signals.AsNoTracking()
                .Where(s => s.GuestId == guestId && signalIds.Contains(s.Id))
                .ToListAsync(cancellationToken).ConfigureAwait(false);
        var signalsById = signals.ToDictionary(
            s => s.Id,
            s => new SignalRow(s.Id, Display.Name(s.Kind), s.Source, s.OccurredAt, SignalContent(s.Payload)));

        return [.. facts.Select(f =>
        {
            var rows = audit.Where(a => a.FactId == f.Id).ToList();
            return new ProvenanceRow(
                FactRow.From(f),
                [.. rows.Select(a => a.Actor).Distinct(StringComparer.Ordinal)],
                [.. rows.SelectMany(a => a.SignalIds).Distinct()
                    .Select(id => signalsById.GetValueOrDefault(id))
                    .OfType<SignalRow>()
                    .OrderBy(s => s.OccurredAt)
                    .Take(MaxSignalsPerFact)]);
        })];
    }

    /// <summary>The Aggregates tab, by dimension, strongest first.</summary>
    public async Task<IReadOnlyList<AggregateRow>> GetAggregatesAsync(Guid tenantId, Guid guestId, CancellationToken cancellationToken = default)
    {
        await using var scope = TenantScope.Create(scopes, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        var rows = await db.BehaviourAggregates.AsNoTracking()
            .Where(a => a.GuestId == guestId)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. rows
            .OrderBy(a => a.Dimension).ThenByDescending(a => a.Score).ThenBy(a => a.Key, StringComparer.Ordinal)
            .Select(a => new AggregateRow(Display.Name(a.Dimension), a.Key, a.Score, a.UpdatedAt))];
    }

    /// <summary>The Profile filters tab, or null when no profile was built yet.</summary>
    public async Task<ProfileView?> GetProfileAsync(Guid tenantId, Guid guestId, CancellationToken cancellationToken = default)
    {
        await using var scope = TenantScope.Create(scopes, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        var row = await db.GuestProfiles.AsNoTracking()
            .FirstOrDefaultAsync(p => p.GuestId == guestId, cancellationToken).ConfigureAwait(false);
        return row is null ? null : new ProfileView(row.ToProfile(), row.EmbeddingModel, row.EmbeddingDueAt, row.UpdatedAt);
    }

    /// <summary>The CDP traits tab, or null when the guest was never synced.</summary>
    public async Task<CdpView?> GetCdpAsync(Guid tenantId, Guid guestId, CancellationToken cancellationToken = default)
    {
        await using var scope = TenantScope.Create(scopes, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        var state = await db.CdpSyncStates.AsNoTracking()
            .FirstOrDefaultAsync(s => s.GuestId == guestId, cancellationToken).ConfigureAwait(false);
        return state is null
            ? null
            : new CdpView(
                Display.Name(state.Status), state.SyncedAt, state.Sinks, Traits(state.Traits), state.Attempts, state.LastError, state.RetryAt);
    }

    /// <inheritdoc />
    public async Task<Guid?> LatestGuestAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        await using var scope = TenantScope.Create(scopes, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        return await db.Guests.AsNoTracking()
            .Where(g => g.Status == GuestStatus.Active && g.MergedInto == null && !g.IsSynthetic)
            .OrderByDescending(g => g.LastSeenAt).ThenByDescending(g => g.Id)
            .Select(g => (Guid?)g.Id)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<Guid?> MergedIntoAsync(Guid tenantId, Guid guestId, CancellationToken cancellationToken = default)
    {
        await using var scope = TenantScope.Create(scopes, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        return await db.Guests.AsNoTracking().Where(g => g.Id == guestId).Select(g => g.MergedInto)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<InspectorChange>> GetChangesAsync(
        Guid tenantId, Guid guestId, DateTimeOffset? since, int max, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(max);
        await using var scope = TenantScope.Create(scopes, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        var audits = db.FactAudits.AsNoTracking().Where(a => a.GuestId == guestId);
        if (since is { } from)
        {
            audits = audits.Where(a => a.At >= from);
        }

        // fact_audit has a cascading foreign key to memory_fact, so every row has its fact.
        var rows = await (
                from a in audits
                join f in db.MemoryFacts.AsNoTracking() on a.FactId equals f.Id
                orderby a.At descending, a.Id descending
                select new { Audit = a, Fact = f })
            .Take(max)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. rows.Select(r => new InspectorChange(
            r.Audit.Id, r.Audit.At, Display.Name(r.Audit.Action), r.Audit.Actor, FactRow.From(r.Fact)))];
    }

    /// <summary>A signal's text, or (for a behaviour signal) its data as compact JSON, cut to <see cref="MaxSignalContent"/>.</summary>
    internal static string? SignalContent(string payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var content = root.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String
                ? text.GetString()
                : root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
                    ? data.GetRawText()
                    : null;
            return content is { Length: > MaxSignalContent } ? content[..MaxSignalContent] + "…" : content;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static List<KeyValuePair<string, string>> Traits(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind != JsonValueKind.Object
                ? []
                : [.. document.RootElement.EnumerateObject()
                    .OrderBy(p => p.Name, StringComparer.Ordinal)
                    .Select(p => KeyValuePair.Create(p.Name, p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() ?? string.Empty : p.Value.GetRawText()))];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
