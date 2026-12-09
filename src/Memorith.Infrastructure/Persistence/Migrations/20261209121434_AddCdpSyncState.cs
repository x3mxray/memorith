using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Memorith.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddCdpSyncState : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "cdp_sync_state",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    guest_id = table.Column<Guid>(type: "uuid", nullable: false),
                    traits_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    traits = table.Column<string>(type: "jsonb", nullable: false),
                    sinks = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    synced_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    retry_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    attempts = table.Column<int>(type: "integer", nullable: false),
                    last_error = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_cdp_sync_state", x => new { x.tenant_id, x.guest_id });
                    table.ForeignKey(
                        name: "fk_cdp_sync_state_guests_guest_id",
                        column: x => x.guest_id,
                        principalTable: "guest",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_cdp_sync_state_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenant",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_cdp_sync_state_guest_id",
                table: "cdp_sync_state",
                column: "guest_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_cdp_sync_state_retry_at",
                table: "cdp_sync_state",
                column: "retry_at",
                filter: "retry_at IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "cdp_sync_state");
        }
    }
}
