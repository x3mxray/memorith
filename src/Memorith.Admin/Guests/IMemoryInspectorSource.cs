namespace Memorith.Admin.Guests;

/// <summary>
/// The reads the Memory Inspector (T4d.7) polls. <see cref="GuestExplorer"/> implements them. Like the explorer, none of
/// them writes the access log: the page logs once per opened guest through <c>GuestDataPage.LoadGuestDataAsync</c>, and
/// the reads it repeats while polling are part of that opening.
/// </summary>
public interface IMemoryInspectorSource
{
    Task<string?> TenantNameAsync(Guid tenantId, CancellationToken cancellationToken = default);

    /// <summary>Whether the tenant has the guest. Reads no guest data, so it may run before the access is logged.</summary>
    Task<bool> ExistsAsync(Guid tenantId, Guid guestId, CancellationToken cancellationToken = default);

    /// <summary>Finds a guest by an external reference; a merged guest resolves to the guest it was merged into.</summary>
    Task<GuestSearchResult> FindAsync(Guid tenantId, string? kind, string? value, CancellationToken cancellationToken = default);

    /// <summary>
    /// The tenant's most recently seen guest that is active, not merged into another guest and not synthetic (a persona),
    /// or null when it has none.
    /// </summary>
    Task<Guid?> LatestGuestAsync(Guid tenantId, CancellationToken cancellationToken = default);

    /// <summary>The guest this guest was merged into, or null when it was not merged.</summary>
    Task<Guid?> MergedIntoAsync(Guid tenantId, Guid guestId, CancellationToken cancellationToken = default);

    Task<GuestSummary?> GetSummaryAsync(Guid tenantId, Guid guestId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<FactRow>> GetActiveFactsAsync(Guid tenantId, Guid guestId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The guest's fact changes, newest first: at most <paramref name="max"/> rows, only those at or after
    /// <paramref name="since"/> when it is given.
    /// </summary>
    Task<IReadOnlyList<InspectorChange>> GetChangesAsync(
        Guid tenantId, Guid guestId, DateTimeOffset? since, int max, CancellationToken cancellationToken = default);
}
