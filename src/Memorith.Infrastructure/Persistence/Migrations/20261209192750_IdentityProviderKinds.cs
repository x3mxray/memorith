using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Memorith.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class IdentityProviderKinds : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "kind",
                table: "identity_link",
                type: "character varying(64)",
                maxLength: 64,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(32)",
                oldMaxLength: 32);

            // ADR-0019: the kinds that were fixed in code become configured identity providers.
            migrationBuilder.Sql("UPDATE identity_link SET kind = 'email' WHERE kind = 'email_sha256';");
            migrationBuilder.Sql("UPDATE identity_link SET kind = 'ordercloud' WHERE kind = 'ordercloud_user';");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("UPDATE identity_link SET kind = 'email_sha256' WHERE kind = 'email';");
            migrationBuilder.Sql("UPDATE identity_link SET kind = 'ordercloud_user' WHERE kind = 'ordercloud';");

            migrationBuilder.AlterColumn<string>(
                name: "kind",
                table: "identity_link",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(64)",
                oldMaxLength: 64);
        }
    }
}
