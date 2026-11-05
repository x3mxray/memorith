using System.Data.Common;
using Memorith.Core.Guests;
using Memorith.Core.Intake;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Memorith.Infrastructure.Persistence;

/// <summary>
/// Find-or-create of a guest by one external reference, safe under concurrency. In the caller's
/// transaction it inserts a new guest and claims the reference in <c>identity_link</c> with
/// <c>INSERT ... ON CONFLICT DO NOTHING</c> on the unique <c>(tenant_id, kind, value)</c> index. If another
/// writer claimed the reference first (the insert blocks until that transaction ends), the new guest is
/// deleted again and the existing one is returned. A merged guest resolves to its merge target.
/// </summary>
internal sealed class GuestResolver(MemorithDbContext db) : IGuestResolver
{
    public async Task<GuestResolution> ResolveAsync(Guid tenantId, IdentityKind kind, string value, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (kind == IdentityKind.EmailSha256 && !EmailHash.IsHash(value))
        {
            throw new ArgumentException("Email references must be SHA-256 hashes.", nameof(value));
        }

        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Guest resolution must run inside the caller's transaction.");
        }

        var kindName = SnakeCaseEnumConverter<IdentityKind>.ToDatabase(kind);
        if (await FindAsync(tenantId, kindName, value, cancellationToken).ConfigureAwait(false) is { } existing)
        {
            return existing;
        }

        var guestId = Guid.CreateVersion7(at);
        var active = SnakeCaseEnumConverter<GuestStatus>.ToDatabase(GuestStatus.Active);
        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO guest (id, tenant_id, status, last_seen_at, is_synthetic, created_at)
            VALUES ({guestId}, {tenantId}, {active}, {at}, false, {at})
            """,
            cancellationToken).ConfigureAwait(false);

        var claimed = await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO identity_link (id, tenant_id, guest_id, kind, value, created_at)
            VALUES ({Guid.CreateVersion7(at)}, {tenantId}, {guestId}, {kindName}, {value}, {at})
            ON CONFLICT (tenant_id, kind, value) DO NOTHING
            """,
            cancellationToken).ConfigureAwait(false);

        if (claimed == 1)
        {
            return new GuestResolution(guestId, GuestStatus.Active, Created: true);
        }

        // Lost the race: drop the guest this call created and use the winner's.
        await db.Database.ExecuteSqlAsync(
            $"DELETE FROM guest WHERE id = {guestId} AND tenant_id = {tenantId}",
            cancellationToken).ConfigureAwait(false);
        return await FindAsync(tenantId, kindName, value, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The identity link that won the race is not visible.");
    }

    private async Task<GuestResolution?> FindAsync(Guid tenantId, string kindName, string value, CancellationToken cancellationToken)
    {
        var connection = db.Database.GetDbConnection();
        await using var command = connection.CreateCommand();
        command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();

        // One merge hop: a merge moves the source guest's links to the target, so a link that still points
        // at a merged guest exists only while a merge is in flight.
        command.CommandText =
            """
            SELECT COALESCE(t.id, g.id), COALESCE(t.status, g.status)
            FROM identity_link l
            JOIN guest g ON g.id = l.guest_id AND g.tenant_id = l.tenant_id
            LEFT JOIN guest t ON t.id = g.merged_into AND t.tenant_id = g.tenant_id
            WHERE l.tenant_id = @tenant AND l.kind = @kind AND l.value = @value
            """;
        AddParameter(command, "tenant", tenantId);
        AddParameter(command, "kind", kindName);
        AddParameter(command, "value", value);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new GuestResolution(
            reader.GetGuid(0),
            SnakeCaseEnumConverter<GuestStatus>.FromDatabase(reader.GetString(1)),
            Created: false);
    }

    private static void AddParameter(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}
