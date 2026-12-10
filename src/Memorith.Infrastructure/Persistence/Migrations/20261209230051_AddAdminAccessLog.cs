using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Memorith.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// Adds <c>admin_access_log</c> (T3b.2, architecture §4.5, §10): who looked at or changed which guest's data. The table is
    /// append-only: a trigger refuses UPDATE, DELETE and TRUNCATE for every role (the owner included, so a retention job needs a
    /// deliberate migration), <c>memorith_admin</c> gets INSERT only, and <c>memorith_app</c> loses the UPDATE and DELETE its
    /// default privileges gave it.
    /// </summary>
    public partial class AddAdminAccessLog : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "admin_access_log",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    admin_user_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    admin_user_name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    action = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    guest_id = table.Column<Guid>(type: "uuid", nullable: false),
                    details = table.Column<string>(type: "jsonb", nullable: false),
                    at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_admin_access_log", x => x.id);
                    table.ForeignKey(
                        name: "fk_admin_access_log_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenant",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_admin_access_log_admin_user_id_at",
                table: "admin_access_log",
                columns: new[] { "admin_user_id", "at" });

            migrationBuilder.CreateIndex(
                name: "ix_admin_access_log_tenant_id_guest_id_at",
                table: "admin_access_log",
                columns: new[] { "tenant_id", "guest_id", "at" });

            migrationBuilder.Sql("""
                CREATE OR REPLACE FUNCTION memorith_admin_access_log_append_only() RETURNS trigger
                LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION 'admin_access_log is append-only (% refused)', TG_OP USING ERRCODE = 'insufficient_privilege';
                END
                $$;

                CREATE TRIGGER admin_access_log_append_only
                    BEFORE UPDATE OR DELETE ON admin_access_log
                    FOR EACH ROW EXECUTE FUNCTION memorith_admin_access_log_append_only();

                CREATE TRIGGER admin_access_log_no_truncate
                    BEFORE TRUNCATE ON admin_access_log
                    FOR EACH STATEMENT EXECUTE FUNCTION memorith_admin_access_log_append_only();

                REVOKE UPDATE, DELETE, TRUNCATE ON admin_access_log FROM memorith_app;
                GRANT INSERT ON admin_access_log TO memorith_admin;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER IF EXISTS admin_access_log_no_truncate ON admin_access_log;
                DROP TRIGGER IF EXISTS admin_access_log_append_only ON admin_access_log;
                DROP FUNCTION IF EXISTS memorith_admin_access_log_append_only();
                """);

            migrationBuilder.DropTable(
                name: "admin_access_log");
        }
    }
}
