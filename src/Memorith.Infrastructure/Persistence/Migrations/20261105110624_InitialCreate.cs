using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Memorith.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InitialCreate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterDatabase()
                .Annotation("Npgsql:PostgresExtension:vector", ",,");

            migrationBuilder.CreateTable(
                name: "tenant",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    settings = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'{}'::jsonb"),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_tenant", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "guest",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    merged_into = table.Column<Guid>(type: "uuid", nullable: true),
                    last_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    is_synthetic = table.Column<bool>(type: "boolean", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_guest", x => x.id);
                    table.ForeignKey(
                        name: "fk_guest_guest_merged_into",
                        column: x => x.merged_into,
                        principalTable: "guest",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_guest_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenant",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "signal_dedupe",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    event_id = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    signal_id = table.Column<Guid>(type: "uuid", nullable: false),
                    occurred_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_signal_dedupe", x => new { x.tenant_id, x.event_id });
                    table.ForeignKey(
                        name: "fk_signal_dedupe_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenant",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "consent",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    guest_id = table.Column<Guid>(type: "uuid", nullable: false),
                    purpose = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    granted = table.Column<bool>(type: "boolean", nullable: false),
                    source = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_consent", x => x.id);
                    table.ForeignKey(
                        name: "fk_consent_guests_guest_id",
                        column: x => x.guest_id,
                        principalTable: "guest",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_consent_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenant",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "identity_link",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    guest_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    value = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_identity_link", x => x.id);
                    table.ForeignKey(
                        name: "fk_identity_link_guest_guest_id",
                        column: x => x.guest_id,
                        principalTable: "guest",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_identity_link_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenant",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            // signal is partitioned by month on occurred_at. EF cannot model PARTITION BY, so the table is
            // created here by hand; it must match SignalConfiguration (and the model snapshot) exactly.
            // A primary key on a partitioned table must include the partition key, hence (id, occurred_at).
            // Idempotency on (tenant_id, event_id) is enforced by signal_dedupe, not by this table.
            migrationBuilder.Sql(
                """
                CREATE TABLE signal (
                    id uuid NOT NULL,
                    occurred_at timestamp with time zone NOT NULL,
                    tenant_id uuid NOT NULL,
                    guest_id uuid NOT NULL,
                    kind character varying(32) NOT NULL,
                    event_id character varying(256) NOT NULL,
                    source character varying(64) NOT NULL,
                    payload jsonb NOT NULL,
                    received_at timestamp with time zone NOT NULL,
                    processed_at timestamp with time zone NULL,
                    extraction_state character varying(32) NOT NULL,
                    CONSTRAINT pk_signal PRIMARY KEY (id, occurred_at),
                    CONSTRAINT fk_signal_guest_guest_id FOREIGN KEY (guest_id) REFERENCES guest (id) ON DELETE CASCADE,
                    CONSTRAINT fk_signal_tenants_tenant_id FOREIGN KEY (tenant_id) REFERENCES tenant (id) ON DELETE RESTRICT
                ) PARTITION BY RANGE (occurred_at);

                -- Catches rows outside every monthly partition so an insert never fails.
                CREATE TABLE signal_default PARTITION OF signal DEFAULT;
                """);

            // Monthly partitions are named signal_pYYYY_MM and cover one calendar month in UTC.
            // memorith_ensure_signal_partitions(n) creates the current month and the next n months and is
            // idempotent; the maintenance job (T5.2) calls it ahead of time and drops expired partitions
            // together with their signal_dedupe rows. Create partitions before rows for that month arrive:
            // Postgres refuses to attach a month while signal_default holds rows in its range.
            migrationBuilder.Sql(
                """
                CREATE OR REPLACE FUNCTION memorith_create_signal_partition(p_month date)
                RETURNS text
                LANGUAGE plpgsql
                AS $$
                DECLARE
                    v_month timestamp := date_trunc('month', p_month::timestamp);
                    v_name  text := format('signal_p%s', to_char(v_month, 'YYYY_MM'));
                BEGIN
                    EXECUTE format(
                        'CREATE TABLE IF NOT EXISTS %I PARTITION OF signal FOR VALUES FROM (%L) TO (%L)',
                        v_name,
                        v_month AT TIME ZONE 'UTC',
                        (v_month + interval '1 month') AT TIME ZONE 'UTC');
                    RETURN v_name;
                END;
                $$;

                CREATE OR REPLACE FUNCTION memorith_ensure_signal_partitions(p_months_ahead integer DEFAULT 1)
                RETURNS SETOF text
                LANGUAGE plpgsql
                AS $$
                DECLARE
                    v_current date := date_trunc('month', now() AT TIME ZONE 'UTC')::date;
                BEGIN
                    FOR i IN 0..p_months_ahead LOOP
                        RETURN NEXT memorith_create_signal_partition((v_current + make_interval(months => i))::date);
                    END LOOP;
                END;
                $$;

                SELECT memorith_ensure_signal_partitions(1);
                """);

            migrationBuilder.CreateIndex(
                name: "ix_consent_guest_id",
                table: "consent",
                column: "guest_id");

            migrationBuilder.CreateIndex(
                name: "ix_consent_tenant_id_guest_id_purpose",
                table: "consent",
                columns: new[] { "tenant_id", "guest_id", "purpose" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_guest_merged_into",
                table: "guest",
                column: "merged_into");

            migrationBuilder.CreateIndex(
                name: "ix_guest_tenant_id_last_seen_at",
                table: "guest",
                columns: new[] { "tenant_id", "last_seen_at" });

            migrationBuilder.CreateIndex(
                name: "ix_identity_link_guest_id",
                table: "identity_link",
                column: "guest_id");

            migrationBuilder.CreateIndex(
                name: "ix_identity_link_tenant_id_kind_value",
                table: "identity_link",
                columns: new[] { "tenant_id", "kind", "value" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_signal_guest_id",
                table: "signal",
                column: "guest_id");

            migrationBuilder.CreateIndex(
                name: "ix_signal_tenant_id_guest_id_occurred_at",
                table: "signal",
                columns: new[] { "tenant_id", "guest_id", "occurred_at" });

            migrationBuilder.CreateIndex(
                name: "ix_signal_dedupe_occurred_at",
                table: "signal_dedupe",
                column: "occurred_at");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "consent");

            migrationBuilder.DropTable(
                name: "identity_link");

            migrationBuilder.Sql(
                """
                DROP FUNCTION IF EXISTS memorith_ensure_signal_partitions(integer);
                DROP FUNCTION IF EXISTS memorith_create_signal_partition(date);
                """);

            // Dropping the partitioned parent drops every partition.
            migrationBuilder.DropTable(
                name: "signal");

            migrationBuilder.DropTable(
                name: "signal_dedupe");

            migrationBuilder.DropTable(
                name: "guest");

            migrationBuilder.DropTable(
                name: "tenant");
        }
    }
}
