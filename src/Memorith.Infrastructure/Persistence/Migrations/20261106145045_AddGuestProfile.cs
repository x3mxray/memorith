using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Pgvector;

#nullable disable

namespace Memorith.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddGuestProfile : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "guest_profile",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    guest_id = table.Column<Guid>(type: "uuid", nullable: false),
                    profile_embedding = table.Column<HalfVector>(type: "halfvec(512)", nullable: true),
                    embedding_model = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    profile_text_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    filters = table.Column<string>(type: "jsonb", nullable: false),
                    top_affinities = table.Column<string>(type: "jsonb", nullable: false),
                    profile_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    embedding_due_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_guest_profile", x => new { x.tenant_id, x.guest_id });
                    table.ForeignKey(
                        name: "fk_guest_profile_guest_guest_id",
                        column: x => x.guest_id,
                        principalTable: "guest",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_guest_profile_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenant",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_guest_profile_embedding_due_at",
                table: "guest_profile",
                column: "embedding_due_at",
                filter: "embedding_due_at IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_guest_profile_guest_id",
                table: "guest_profile",
                column: "guest_id",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "guest_profile");
        }
    }
}
