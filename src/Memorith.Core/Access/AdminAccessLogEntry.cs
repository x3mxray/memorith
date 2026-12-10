using Memorith.Core.Tenancy;

namespace Memorith.Core.Access;

/// <summary>What a staff member did with a guest's data (<c>admin_access_log.action</c>).</summary>
public enum AdminAccessAction
{
    /// <summary>Opened (loaded) the guest's data.</summary>
    View,

    /// <summary>Exported the guest's data (subject access request).</summary>
    Export,

    /// <summary>Changed the guest's memory (added or deleted a fact).</summary>
    Edit,

    /// <summary>Started the guest's erasure.</summary>
    Erase,

    /// <summary>Ran a playground (recommendation or extraction) against the guest, as a dry run.</summary>
    PlaygroundRun,
}

/// <summary>
/// One row of <c>admin_access_log</c> (architecture §4.5, §10): who looked at or changed which guest's data, for GDPR
/// accountability. Append-only: the database refuses UPDATE, DELETE and TRUNCATE on the table. <see cref="Details"/>
/// says what was opened or done, never the guest's data itself (no identifiers, fact values or text).
/// </summary>
public sealed class AdminAccessLogEntry : ITenantOwned
{
    public const int MaxUserIdLength = 128;
    public const int MaxUserNameLength = 256;

    public AdminAccessLogEntry(
        Guid id,
        Guid tenantId,
        string adminUserId,
        string adminUserName,
        AdminAccessAction action,
        Guid guestId,
        string details,
        DateTimeOffset at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(adminUserId);
        ArgumentException.ThrowIfNullOrWhiteSpace(adminUserName);
        ArgumentException.ThrowIfNullOrWhiteSpace(details);
        if (tenantId == Guid.Empty || guestId == Guid.Empty)
        {
            throw new ArgumentException("An access log row needs a tenant and a guest.");
        }

        Id = id;
        TenantId = tenantId;
        AdminUserId = Cut(adminUserId.Trim(), MaxUserIdLength);
        AdminUserName = Cut(adminUserName.Trim(), MaxUserNameLength);
        Action = action;
        GuestId = guestId;
        Details = details;
        At = at;
    }

    public Guid Id { get; private set; }

    public Guid TenantId { get; private set; }

    /// <summary>The staff account's id (the admin identity user id, stable across renames).</summary>
    public string AdminUserId { get; private set; }

    /// <summary>The staff account's user name at the time, so the log stays readable after the account is gone.</summary>
    public string AdminUserName { get; private set; }

    public AdminAccessAction Action { get; private set; }

    /// <summary>The guest whose data was accessed. No foreign key: the row outlives the guest's erasure.</summary>
    public Guid GuestId { get; private set; }

    /// <summary>A JSON object (<c>jsonb</c>): what was opened or done, e.g. <c>{"view":"facts","masked":true}</c>.</summary>
    public string Details { get; private set; }

    public DateTimeOffset At { get; private set; }

    private static string Cut(string value, int maxLength) => value.Length <= maxLength ? value : value[..maxLength];
}
