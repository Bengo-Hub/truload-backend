using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TruLoad.Backend.Migrations
{
    /// <inheritdoc />
    public partial class AddSettlementsAndOverloadSplit : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "axle_groups_overloaded_count",
                schema: "weighing",
                table: "weighing_transactions",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "axle_overload_kg",
                schema: "weighing",
                table: "weighing_transactions",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "overload_type",
                schema: "weighing",
                table: "weighing_transactions",
                type: "character varying(10)",
                maxLength: 10,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "gender",
                schema: "weighing",
                table: "vehicle_owners",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "nationality",
                schema: "weighing",
                table: "vehicle_owners",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "case_settlements",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "gen_random_uuid()"),
                    case_register_id = table.Column<Guid>(type: "uuid", nullable: false),
                    prosecution_case_id = table.Column<Guid>(type: "uuid", nullable: true),
                    case_party_id = table.Column<Guid>(type: "uuid", nullable: true),
                    party_role = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    party_driver_id = table.Column<Guid>(type: "uuid", nullable: true),
                    party_vehicle_owner_id = table.Column<Guid>(type: "uuid", nullable: true),
                    status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    method = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    document_number = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    form_snapshot = table.Column<string>(type: "jsonb", nullable: false),
                    acknowledged_payment = table.Column<bool>(type: "boolean", nullable: false),
                    acknowledged_education = table.Column<bool>(type: "boolean", nullable: false),
                    party_signature_path = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    party_signed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    officer_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    officer_name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    officer_signature_path = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    confirmed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    scanned_document_id = table.Column<Guid>(type: "uuid", nullable: true),
                    void_reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    voided_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    voided_by_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    deleted_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    station_id = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_case_settlements", x => x.id);
                    table.CheckConstraint("chk_case_settlement_method", "method IN ('digital', 'scanned')");
                    table.CheckConstraint("chk_case_settlement_role", "party_role IN ('driver', 'owner')");
                    table.CheckConstraint("chk_case_settlement_status", "status IN ('draft', 'party_signed', 'confirmed', 'void')");
                    table.ForeignKey(
                        name: "FK_case_settlements_case_registers_case_register_id",
                        column: x => x.case_register_id,
                        principalTable: "case_registers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_case_settlements_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_case_settlements_prosecution_cases_prosecution_case_id",
                        column: x => x.prosecution_case_id,
                        principalTable: "prosecution_cases",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_case_settlements_stations_station_id",
                        column: x => x.station_id,
                        principalTable: "stations",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateTable(
                name: "person_signatures",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "gen_random_uuid()"),
                    owner_type = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    owner_id = table.Column<Guid>(type: "uuid", nullable: false),
                    blob_path = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    mime_type = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    captured_by_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    deleted_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    station_id = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_person_signatures", x => x.id);
                    table.CheckConstraint("chk_person_signature_owner_type", "owner_type IN ('driver', 'vehicle_owner', 'user')");
                    table.ForeignKey(
                        name: "FK_person_signatures_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_person_signatures_stations_station_id",
                        column: x => x.station_id,
                        principalTable: "stations",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateIndex(
                name: "IX_weighing_transactions_org_overload_type",
                schema: "weighing",
                table: "weighing_transactions",
                columns: new[] { "organization_id", "overload_type", "weighed_at" },
                filter: "\"DeletedAt\" IS NULL AND overload_type IS NOT NULL AND overload_type <> 'none'");

            migrationBuilder.CreateIndex(
                name: "IX_weighing_transactions_org_weighed_at",
                schema: "weighing",
                table: "weighing_transactions",
                columns: new[] { "organization_id", "weighed_at" },
                filter: "\"DeletedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_weighing_transactions_overload_type_pending",
                schema: "weighing",
                table: "weighing_transactions",
                column: "overload_type",
                filter: "overload_type IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_case_settlements_case",
                table: "case_settlements",
                column: "case_register_id");

            migrationBuilder.CreateIndex(
                name: "IX_case_settlements_organization_id",
                table: "case_settlements",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "IX_case_settlements_prosecution_case_id",
                table: "case_settlements",
                column: "prosecution_case_id");

            migrationBuilder.CreateIndex(
                name: "IX_case_settlements_station_id",
                table: "case_settlements",
                column: "station_id");

            migrationBuilder.CreateIndex(
                name: "uq_case_settlements_live_per_party",
                table: "case_settlements",
                columns: new[] { "case_register_id", "party_role" },
                unique: true,
                filter: "status <> 'void' AND deleted_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_person_signatures_organization_id",
                table: "person_signatures",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "IX_person_signatures_station_id",
                table: "person_signatures",
                column: "station_id");

            migrationBuilder.CreateIndex(
                name: "uq_person_signatures_owner",
                table: "person_signatures",
                columns: new[] { "owner_type", "owner_id" },
                unique: true);

            // mv_daily_weighing_stats gains the gross / axle split columns. This migration uses its own
            // dated copy of the view script: older migrations replay CreateMaterializedViews.sql, and
            // that file must not reference columns that only exist from this migration on.
            migrationBuilder.Sql(TruLoad.Backend.Data.Migrations.MigrationScriptHelper.GetScript("CreateMaterializedViews_20261204_OverloadSplit.sql"));
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The daily stats view reads the overload columns dropped below, so it goes first. The
            // previous migration's script recreates it when that migration is reapplied.
            migrationBuilder.Sql("DROP MATERIALIZED VIEW IF EXISTS mv_daily_weighing_stats CASCADE;");

            migrationBuilder.DropTable(
                name: "case_settlements");

            migrationBuilder.DropTable(
                name: "person_signatures");

            migrationBuilder.DropIndex(
                name: "IX_weighing_transactions_org_overload_type",
                schema: "weighing",
                table: "weighing_transactions");

            migrationBuilder.DropIndex(
                name: "IX_weighing_transactions_org_weighed_at",
                schema: "weighing",
                table: "weighing_transactions");

            migrationBuilder.DropIndex(
                name: "IX_weighing_transactions_overload_type_pending",
                schema: "weighing",
                table: "weighing_transactions");

            migrationBuilder.DropColumn(
                name: "axle_groups_overloaded_count",
                schema: "weighing",
                table: "weighing_transactions");

            migrationBuilder.DropColumn(
                name: "axle_overload_kg",
                schema: "weighing",
                table: "weighing_transactions");

            migrationBuilder.DropColumn(
                name: "overload_type",
                schema: "weighing",
                table: "weighing_transactions");

            migrationBuilder.DropColumn(
                name: "gender",
                schema: "weighing",
                table: "vehicle_owners");

            migrationBuilder.DropColumn(
                name: "nationality",
                schema: "weighing",
                table: "vehicle_owners");
        }
    }
}
