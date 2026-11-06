using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Memorith.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// Creates the database roles that production logins join (T3b.1, ADR-0013, architecture §10.4):
    /// <list type="bullet">
    /// <item><c>memorith_app</c>: the API and the workers. Read/write on the shopper tables in <c>public</c>; no access to <c>admin_identity</c>.</item>
    /// <item><c>memorith_admin</c>: Memorith Admin. Read-only on the shopper tables, plus the writes that admin actions need
    /// (facts and their audit through the write cycle, the shared cache). Its <c>admin_identity</c> grants come from the admin identity migrations.</item>
    /// </list>
    /// Both are <c>NOLOGIN</c> group roles, so no password lives in a migration: production creates login roles that are members
    /// (<c>CREATE ROLE memorith_api LOGIN PASSWORD '...' IN ROLE memorith_app</c>). Roles are cluster-wide, so creation is guarded and
    /// tolerates a concurrent migration of another database on the same server; Down revokes the grants but keeps the roles.
    /// Tables created by later migrations are covered by the default privileges (for tables created by the migrating role).
    /// </summary>
    public partial class AddDatabaseRoles : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF NOT EXISTS (SELECT FROM pg_catalog.pg_roles WHERE rolname = 'memorith_app') THEN
                        BEGIN
                            CREATE ROLE memorith_app NOLOGIN;
                        EXCEPTION WHEN duplicate_object OR unique_violation THEN NULL;
                        END;
                    END IF;
                    IF NOT EXISTS (SELECT FROM pg_catalog.pg_roles WHERE rolname = 'memorith_admin') THEN
                        BEGIN
                            CREATE ROLE memorith_admin NOLOGIN;
                        EXCEPTION WHEN duplicate_object OR unique_violation THEN NULL;
                        END;
                    END IF;
                END
                $$;

                -- memorith_app: the API and the workers.
                GRANT USAGE ON SCHEMA public TO memorith_app;
                GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO memorith_app;
                GRANT USAGE, SELECT, UPDATE ON ALL SEQUENCES IN SCHEMA public TO memorith_app;
                ALTER DEFAULT PRIVILEGES IN SCHEMA public GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO memorith_app;
                ALTER DEFAULT PRIVILEGES IN SCHEMA public GRANT USAGE, SELECT, UPDATE ON SEQUENCES TO memorith_app;

                -- memorith_admin: read-only on shopper data ...
                GRANT USAGE ON SCHEMA public TO memorith_admin;
                GRANT SELECT ON ALL TABLES IN SCHEMA public TO memorith_admin;
                ALTER DEFAULT PRIVILEGES IN SCHEMA public GRANT SELECT ON TABLES TO memorith_admin;

                -- ... plus the writes admin actions need: add/delete a fact through the write cycle (fact change + audit row)
                -- and the shared HybridCache L2 table. Later admin tasks add their own grants (admin_access_log, personas, erasure).
                GRANT INSERT, UPDATE ON memory_fact TO memorith_admin;
                GRANT INSERT ON fact_audit TO memorith_admin;
                GRANT SELECT, INSERT, UPDATE, DELETE ON cache_entry TO memorith_admin;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                ALTER DEFAULT PRIVILEGES IN SCHEMA public REVOKE ALL ON TABLES FROM memorith_app, memorith_admin;
                ALTER DEFAULT PRIVILEGES IN SCHEMA public REVOKE ALL ON SEQUENCES FROM memorith_app;
                REVOKE ALL ON ALL TABLES IN SCHEMA public FROM memorith_app, memorith_admin;
                REVOKE ALL ON ALL SEQUENCES IN SCHEMA public FROM memorith_app;
                REVOKE USAGE ON SCHEMA public FROM memorith_app, memorith_admin;
                """);
        }
    }
}
