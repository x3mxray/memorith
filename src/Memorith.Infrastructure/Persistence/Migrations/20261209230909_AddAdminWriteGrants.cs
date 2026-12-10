using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Memorith.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// The grants Memorith Admin's fact actions need (T3b.3, architecture §10.4), now that Admin adds and deletes facts
    /// through the fact writer and publishes <c>MemoryChanged</c> through the outbox:
    /// <list type="bullet">
    /// <item><c>guest</c>: the write cycle locks the guest row with <c>SELECT ... FOR UPDATE</c>, which PostgreSQL allows only
    /// with UPDATE on some column. Admin gets it on <c>last_seen_at</c> alone, the least harmful column; it never updates it.</item>
    /// <item><c>fact_audit</c>: forgetting a fact clears the <c>before</c>/<c>after</c> snapshots of its earlier audit rows, so
    /// UPDATE on those two columns only.</item>
    /// <item>The <c>wolverine</c> schema (outbox and partition queues): created here if missing, so its grants and default
    /// privileges exist before Wolverine creates its tables at the first start of a service running as the owner. Both
    /// service roles get DML on its tables; neither may create objects in it.</item>
    /// </list>
    /// </summary>
    public partial class AddAdminWriteGrants : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                GRANT UPDATE (last_seen_at) ON guest TO memorith_admin;
                GRANT UPDATE (before, after) ON fact_audit TO memorith_admin;

                CREATE SCHEMA IF NOT EXISTS wolverine;
                GRANT USAGE ON SCHEMA wolverine TO memorith_app, memorith_admin;
                GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA wolverine TO memorith_app, memorith_admin;
                GRANT USAGE, SELECT, UPDATE ON ALL SEQUENCES IN SCHEMA wolverine TO memorith_app, memorith_admin;
                ALTER DEFAULT PRIVILEGES IN SCHEMA wolverine GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO memorith_app, memorith_admin;
                ALTER DEFAULT PRIVILEGES IN SCHEMA wolverine GRANT USAGE, SELECT, UPDATE ON SEQUENCES TO memorith_app, memorith_admin;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The schema is kept: Wolverine owns its contents.
            migrationBuilder.Sql("""
                ALTER DEFAULT PRIVILEGES IN SCHEMA wolverine REVOKE ALL ON TABLES FROM memorith_app, memorith_admin;
                ALTER DEFAULT PRIVILEGES IN SCHEMA wolverine REVOKE ALL ON SEQUENCES FROM memorith_app, memorith_admin;
                REVOKE ALL ON ALL TABLES IN SCHEMA wolverine FROM memorith_app, memorith_admin;
                REVOKE ALL ON ALL SEQUENCES IN SCHEMA wolverine FROM memorith_app, memorith_admin;
                REVOKE USAGE ON SCHEMA wolverine FROM memorith_app, memorith_admin;
                REVOKE UPDATE (before, after) ON fact_audit FROM memorith_admin;
                REVOKE UPDATE (last_seen_at) ON guest FROM memorith_admin;
                """);
        }
    }
}
