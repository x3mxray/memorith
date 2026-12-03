using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Memorith.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddFactAbout : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "about",
                table: "memory_fact",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "self");

            migrationBuilder.AddColumn<string>(
                name: "about_relation",
                table: "memory_fact",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "about",
                table: "memory_fact");

            migrationBuilder.DropColumn(
                name: "about_relation",
                table: "memory_fact");
        }
    }
}
