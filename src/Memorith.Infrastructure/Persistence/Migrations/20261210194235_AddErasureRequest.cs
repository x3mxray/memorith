using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Memorith.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// GDPR erasure (T5.1): the <c>erasure_request</c> table (the tombstone, with the erased guest row) and the grants Memorith
    /// Admin's erasure button needs: INSERT on <c>erasure_request</c>, and UPDATE on <c>guest.status</c> to mark the guest
    /// erasing. <c>memorith_app</c> gets its DML through the default privileges of <c>AddDatabaseRoles</c>.
    /// </summary>
    public partial class AddErasureRequest : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "erasure_request",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    guest_id = table.Column<Guid>(type: "uuid", nullable: false),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    requested_by = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    requested_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    cdp = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    retry_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    attempts = table.Column<int>(type: "integer", nullable: false),
                    last_error = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    deleted = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'{}'::jsonb")
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_erasure_request", x => x.id);
                    table.ForeignKey(
                        name: "fk_erasure_request_guests_guest_id",
                        column: x => x.guest_id,
                        principalTable: "guest",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_erasure_request_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenant",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_erasure_request_guest_id_pending",
                table: "erasure_request",
                column: "guest_id",
                unique: true,
                filter: "status = 'pending'");

            migrationBuilder.CreateIndex(
                name: "ix_erasure_request_retry_at",
                table: "erasure_request",
                column: "retry_at",
                filter: "retry_at IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_erasure_request_tenant_id_guest_id",
                table: "erasure_request",
                columns: new[] { "tenant_id", "guest_id" });

            migrationBuilder.Sql("""
                GRANT INSERT ON erasure_request TO memorith_admin;
                GRANT UPDATE (status) ON guest TO memorith_admin;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("REVOKE UPDATE (status) ON guest FROM memorith_admin;");

            migrationBuilder.DropTable(
                name: "erasure_request");
        }
    }
}
