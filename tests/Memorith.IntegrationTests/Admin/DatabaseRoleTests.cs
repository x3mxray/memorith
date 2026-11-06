using Memorith.Admin.Identity;
using Memorith.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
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
            """)).ShouldBe(["cache_entry.DELETE,cache_entry.INSERT,cache_entry.UPDATE,fact_audit.INSERT,memory_fact.INSERT,memory_fact.UPDATE"]);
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
