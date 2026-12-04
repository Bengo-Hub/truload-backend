using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace TruLoad.Backend.Migrations
{
    /// <inheritdoc />
    public partial class AddDecisionTimeAndHeartbeats : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "decision_ms",
                schema: "weighing",
                table: "weighing_transactions",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "service_heartbeats",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    slot_start = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    recorded_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    db_latency_ms = table.Column<int>(type: "integer", nullable: false),
                    instance = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_service_heartbeats", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "uq_service_heartbeats_slot",
                table: "service_heartbeats",
                column: "slot_start",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "service_heartbeats");

            migrationBuilder.DropColumn(
                name: "decision_ms",
                schema: "weighing",
                table: "weighing_transactions");
        }
    }
}
