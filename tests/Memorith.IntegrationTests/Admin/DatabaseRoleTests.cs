using Memorith.Admin.Identity;
using Memorith.Core.Guests;
using Memorith.Core.Memory;
using Memorith.Core.Tenancy;
using Memorith.Infrastructure.Persistence;
using Memorith.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shouldly;

namespace Memorith.IntegrationTests.Admin;

/// <summary>
/// Real Postgres permission checks for the database roles: logins that are members of <c>memorith_app</c> (API, workers)
/// and <c>memorith_admin</c> (Admin), created the way production would create them.
/// </summary>
public sealed class DatabaseRoleTests(PostgresFixture postgres)
{
    private const string InsufficientPrivilege = "42501";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Roles_exist_as_group_roles_without_login()
    {
        var connectionString = await AdminTestHost.CreateMigratedDatabaseAsync(postgres);

        var roles = await QueryAsync(connectionString,
            "SELECT rolname || ':' || rolcanlogin FROM pg_roles WHERE rolname IN ('memorith_app', 'memorith_admin') ORDER BY rolname");

        roles.ShouldBe(["memorith_admin:false", "memorith_app:false"]);
    }

    [Fact]
    public async Task Memorith_app_cannot_read_admin_identity_but_can_use_shopper_tables()
    {
        var connectionString = await AdminTestHost.CreateMigratedDatabaseAsync(postgres);
        var app = await CreateLoginAsync(connectionString, "memorith_app");

        foreach (var table in new[] { "users", "roles", "user_roles", "user_logins", "user_tokens", "__ef_migrations_history" })
        {
            var denied = await Should.ThrowAsync<PostgresException>(() => QueryAsync(app, $"SELECT count(*)::text FROM {AdminIdentityDbContext.Schema}.{table}"));
            denied.SqlState.ShouldBe(InsufficientPrivilege, table);
        }

        (await QueryAsync(app, "SELECT count(*)::text FROM tenant")).ShouldBe(["0"]);
        await ExecuteAsync(app, "INSERT INTO tenant (id, name, created_at) VALUES (gen_random_uuid(), 'roles-test', now())");
        await ExecuteAsync(app, "DELETE FROM tenant WHERE name = 'roles-test'");
    }

    [Fact]
    public async Task Memorith_admin_reads_shopper_tables_but_cannot_change_them_outside_its_grants()
    {
        var connectionString = await AdminTestHost.CreateMigratedDatabaseAsync(postgres);
        var admin = await CreateLoginAsync(connectionString, "memorith_admin");

        (await QueryAsync(admin, "SELECT count(*)::text FROM tenant")).ShouldBe(["0"]);
        (await QueryAsync(admin, "SELECT count(*)::text FROM signal")).ShouldBe(["0"]);
        (await QueryAsync(admin, $"SELECT count(*)::text FROM {AdminIdentityDbContext.Schema}.roles")).ShouldBe(["4"]);

        foreach (var statement in new[]
                 {
                     "DELETE FROM tenant",
                     "UPDATE guest SET created_at = now()",
                     "DELETE FROM memory_fact",
                     "DELETE FROM signal",
                     "TRUNCATE identity_link",
                 })
        {
            var denied = await Should.ThrowAsync<PostgresException>(() => ExecuteAsync(admin, statement));
            denied.SqlState.ShouldBe(InsufficientPrivilege, statement);
        }

        // The writes admin actions need.
        (await QueryAsync(admin, """
            SELECT string_agg(table_name || '.' || privilege_type, ',' ORDER BY table_name, privilege_type)
            FROM information_schema.role_table_grants
            WHERE grantee = 'memorith_admin' AND privilege_type <> 'SELECT' AND table_schema = 'public'
            """)).ShouldBe(["admin_access_log.INSERT,cache_entry.DELETE,cache_entry.INSERT,cache_entry.UPDATE,erasure_request.INSERT,fact_audit.INSERT,memory_fact.INSERT,memory_fact.UPDATE"]);
    }

    [Fact]
    public async Task Admin_access_log_is_append_only_for_every_role()
    {
        var connectionString = await AdminTestHost.CreateMigratedDatabaseAsync(postgres);
        var (tenantId, guestId, _) = await SeedGuestWithFactAsync(connectionString);
        var app = await CreateLoginAsync(connectionString, "memorith_app");
        var admin = await CreateLoginAsync(connectionString, "memorith_admin");

        foreach (var login in new[] { connectionString, app, admin })
        {
            await ExecuteAsync(login, $$"""
                INSERT INTO admin_access_log (id, tenant_id, admin_user_id, admin_user_name, action, guest_id, details, at)
                VALUES (gen_random_uuid(), '{{tenantId}}', 'u1', 'jane', 'view', '{{guestId}}', '{"view":"facts"}', now())
                """);
        }

        // The owner (here the superuser) is stopped by the trigger; the service roles already by their grants.
        foreach (var login in new[] { connectionString, app, admin })
        {
            foreach (var statement in new[]
                     {
                         "UPDATE admin_access_log SET admin_user_name = 'someone else'",
                         "DELETE FROM admin_access_log",
                         "TRUNCATE admin_access_log",
                     })
            {
                var denied = await Should.ThrowAsync<PostgresException>(() => ExecuteAsync(login, statement));
                denied.SqlState.ShouldBe(InsufficientPrivilege, statement);
            }
        }

        (await QueryAsync(connectionString, "SELECT count(*)::text FROM admin_access_log")).ShouldBe(["3"]);
    }

    [Fact]
    public async Task Memorith_admin_can_run_the_fact_write_path_and_start_an_erasure_but_nothing_more()
    {
        var connectionString = await AdminTestHost.CreateMigratedDatabaseAsync(postgres);
        var (_, guestId, factId) = await SeedGuestWithFactAsync(connectionString);
        var admin = await CreateLoginAsync(connectionString, "memorith_admin");

        // The write cycle's guest lock, and forgetting a fact (clearing its audit snapshots), in one transaction.
        await ExecuteAsync(admin, $"""
            BEGIN;
            SELECT id FROM guest WHERE id = '{guestId}' FOR UPDATE;
            SELECT id FROM memory_fact WHERE id = '{factId}' FOR UPDATE;
            UPDATE fact_audit SET before = NULL, after = NULL WHERE fact_id = '{factId}';
            COMMIT;
            """);

        // The erasure button (T5.1): mark the guest erasing and add the request, in one transaction.
        await ExecuteAsync(admin, $"""
            BEGIN;
            SELECT id FROM guest WHERE id = '{guestId}' FOR UPDATE;
            UPDATE guest SET status = 'erasing' WHERE id = '{guestId}';
            INSERT INTO erasure_request (id, tenant_id, guest_id, status, requested_by, requested_at, cdp, attempts)
            SELECT gen_random_uuid(), tenant_id, id, 'pending', 'admin/jane', now(), 'pending', 0 FROM guest WHERE id = '{guestId}';
            COMMIT;
            """);

        foreach (var statement in new[]
                 {
                     $"UPDATE guest SET merged_into = NULL WHERE id = '{guestId}'",
                     $"UPDATE erasure_request SET status = 'completed' WHERE guest_id = '{guestId}'",
                     $"DELETE FROM erasure_request WHERE guest_id = '{guestId}'",
                     $"DELETE FROM memory_fact WHERE id = '{factId}'",
                     $"UPDATE fact_audit SET actor = 'someone' WHERE fact_id = '{factId}'",
                     "DELETE FROM fact_audit",
                 })
        {
            var denied = await Should.ThrowAsync<PostgresException>(() => ExecuteAsync(admin, statement));
            denied.SqlState.ShouldBe(InsufficientPrivilege, statement);
        }
    }

    [Fact]
    public async Task Both_service_roles_can_use_tables_wolverine_creates_later()
    {
        var connectionString = await AdminTestHost.CreateMigratedDatabaseAsync(postgres);

        // A table the owner creates after the migrations, as Wolverine does at the first start.
        var table = $"wolverine.t_{Guid.NewGuid():N}";
        await ExecuteAsync(connectionString, $"CREATE TABLE {table} (id uuid PRIMARY KEY, body bytea)");

        foreach (var role in new[] { "memorith_app", "memorith_admin" })
        {
            var login = await CreateLoginAsync(connectionString, role);
            await ExecuteAsync(login, $"INSERT INTO {table} (id, body) VALUES (gen_random_uuid(), NULL)");
            await ExecuteAsync(login, $"DELETE FROM {table}");
            var denied = await Should.ThrowAsync<PostgresException>(() => ExecuteAsync(login, $"CREATE TABLE wolverine.t_{Guid.NewGuid():N} (id int)"));
            denied.SqlState.ShouldBe(InsufficientPrivilege, role);
        }
    }

    [Fact]
    public async Task Admin_identity_tables_are_granted_only_to_memorith_admin()
    {
        var connectionString = await AdminTestHost.CreateMigratedDatabaseAsync(postgres);

        var grantees = await QueryAsync(connectionString, $"""
            SELECT DISTINCT grantee::text FROM information_schema.role_table_grants
            WHERE table_schema = '{AdminIdentityDbContext.Schema}'
              AND grantee NOT IN (SELECT rolname FROM pg_roles WHERE rolsuper) AND grantee <> current_user
            """);

        grantees.ShouldBe(["memorith_admin"]);
    }

    [Fact]
    public async Task Migrations_are_idempotent_when_the_roles_already_exist()
    {
        // Roles are cluster-wide: every other test database already created them, so this exercises the guards.
        var connectionString = await AdminTestHost.CreateMigratedDatabaseAsync(postgres);

        var options = new DbContextOptionsBuilder<AdminIdentityDbContext>();
        AdminIdentityExtensions.ConfigureDbContext(options, connectionString);
        await using var db = new AdminIdentityDbContext(options.Options);
        await db.Database.MigrateAsync(Ct);
        (await db.Database.GetPendingMigrationsAsync(Ct)).ShouldBeEmpty();
    }

    /// <summary>A tenant, a guest and one fact with an audit row, written as the owner.</summary>
    private static async Task<(Guid TenantId, Guid GuestId, Guid FactId)> SeedGuestWithFactAsync(string connectionString)
    {
        var now = DateTimeOffset.UtcNow;
        var tenantId = Guid.CreateVersion7(now);
        var guestId = Guid.CreateVersion7(now);
        await using var services = PostgresFixture.BuildServices(connectionString);
        await using var scope = PostgresFixture.CreateScope(services, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        db.Tenants.Add(new Tenant(tenantId, $"roles-{tenantId:N}", now));
        db.Guests.Add(new Guest(guestId, tenantId, now));
        var fact = MemoryFact.CreateCandidate(
            Guid.CreateVersion7(now), tenantId, guestId, FactType.Preference, "seat", "prefers", "\"aisle\"", "Prefers aisle seats", 0.9, FactSource.Explicit, now);
        db.MemoryFacts.Add(fact);
        db.FactAudits.Add(FactAudit.For(fact, FactAuditAction.Add, before: null, "system/test", [], now));
        await db.SaveChangesAsync(Ct);
        return (tenantId, guestId, fact.Id);
    }

    private static async Task<string> CreateLoginAsync(string connectionString, string groupRole)
    {
        var login = $"t_{groupRole}_{Guid.NewGuid():N}"[..40];
        var password = Guid.NewGuid().ToString("N");
        await ExecuteAsync(connectionString, $"CREATE ROLE {login} LOGIN PASSWORD '{password}' IN ROLE {groupRole}");
        return new NpgsqlConnectionStringBuilder(connectionString) { Username = login, Password = password, Pooling = false }.ConnectionString;
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<List<string>> QueryAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var rows = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            rows.Add(reader.IsDBNull(0) ? string.Empty : reader.GetString(0));
        }

        return rows;
    }
}
