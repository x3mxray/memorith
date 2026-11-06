using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Memorith.Admin.Identity.Migrations
{
    /// <summary>
    /// Locks the <c>admin_identity</c> schema down to the <c>memorith_admin</c> role (T3b.1, ADR-0013). <c>memorith_app</c>
    /// (the API and the workers) and every other role get nothing. The roles are normally created by the Memorith migration
    /// <c>AddDatabaseRoles</c> (run first by the AppHost); the guarded create here keeps this migration independent of that
    /// order, e.g. when the schema lives in its own database. Down revokes the grants but keeps the cluster-wide roles.
    /// </summary>
    public partial class AddAdminIdentityGrants : Migration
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

                REVOKE ALL ON SCHEMA admin_identity FROM PUBLIC;
                REVOKE ALL ON ALL TABLES IN SCHEMA admin_identity FROM PUBLIC;
                REVOKE ALL ON SCHEMA admin_identity FROM memorith_app;
                REVOKE ALL ON ALL TABLES IN SCHEMA admin_identity FROM memorith_app;

                GRANT USAGE ON SCHEMA admin_identity TO memorith_admin;
                GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA admin_identity TO memorith_admin;
                GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA admin_identity TO memorith_admin;
                ALTER DEFAULT PRIVILEGES IN SCHEMA admin_identity GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO memorith_admin;
                ALTER DEFAULT PRIVILEGES IN SCHEMA admin_identity GRANT USAGE, SELECT ON SEQUENCES TO memorith_admin;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                ALTER DEFAULT PRIVILEGES IN SCHEMA admin_identity REVOKE ALL ON TABLES FROM memorith_admin;
                ALTER DEFAULT PRIVILEGES IN SCHEMA admin_identity REVOKE ALL ON SEQUENCES FROM memorith_admin;
                REVOKE ALL ON ALL TABLES IN SCHEMA admin_identity FROM memorith_admin;
                REVOKE ALL ON ALL SEQUENCES IN SCHEMA admin_identity FROM memorith_admin;
                REVOKE USAGE ON SCHEMA admin_identity FROM memorith_admin;
                """);
        }
    }
}
