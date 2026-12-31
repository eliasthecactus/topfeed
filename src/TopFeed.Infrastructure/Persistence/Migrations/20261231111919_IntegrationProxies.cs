using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TopFeed.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class IntegrationProxies : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "paused",
                table: "integrations",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "proxy_failed_at",
                table: "integrations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "proxy_failure_id",
                table: "integrations",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "proxy_id",
                table: "integrations",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "proxy_key",
                table: "integrations",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "proxy_problem",
                table: "integrations",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "proxy_snapshot_id",
                table: "integrations",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "proxy_state",
                table: "integrations",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "read_requested_at",
                table: "integrations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "proxy_id",
                table: "agent_enrollments",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "integration_proxies",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    secret_hash = table.Column<string>(type: "text", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    hostname = table.Column<string>(type: "text", nullable: true),
                    program_version = table.Column<string>(type: "text", nullable: true),
                    remote_ip = table.Column<string>(type: "text", nullable: true),
                    requested_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_contact_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    decided_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    decided_by = table.Column<string>(type: "text", nullable: true),
                    passes_on_agents = table.Column<bool>(type: "boolean", nullable: false),
                    agent_address = table.Column<string>(type: "text", nullable: true),
                    clock_ahead_seconds = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_integration_proxies", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "proxy_snapshots",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    proxy_id = table.Column<Guid>(type: "uuid", nullable: false),
                    integration_id = table.Column<string>(type: "text", nullable: false),
                    read_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    parts = table.Column<int>(type: "integer", nullable: false),
                    records = table.Column<int>(type: "integer", nullable: false),
                    is_complete = table.Column<bool>(type: "boolean", nullable: false),
                    warnings_json = table.Column<string>(type: "jsonb", nullable: false),
                    answers = table.Column<string>(type: "text", nullable: true),
                    held = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_proxy_snapshots", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "proxy_snapshot_parts",
                columns: table => new
                {
                    snapshot_id = table.Column<Guid>(type: "uuid", nullable: false),
                    number = table.Column<int>(type: "integer", nullable: false),
                    records = table.Column<int>(type: "integer", nullable: false),
                    data = table.Column<byte[]>(type: "bytea", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_proxy_snapshot_parts", x => new { x.snapshot_id, x.number });
                    table.ForeignKey(
                        name: "fk_proxy_snapshot_parts_proxy_snapshots_snapshot_id",
                        column: x => x.snapshot_id,
                        principalTable: "proxy_snapshots",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_integrations_proxy_id_proxy_key",
                table: "integrations",
                columns: new[] { "proxy_id", "proxy_key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_integration_proxies_secret_hash",
                table: "integration_proxies",
                column: "secret_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_proxy_snapshots_integration_id",
                table: "proxy_snapshots",
                column: "integration_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "integration_proxies");

            migrationBuilder.DropTable(
                name: "proxy_snapshot_parts");

            migrationBuilder.DropTable(
                name: "proxy_snapshots");

            migrationBuilder.DropIndex(
                name: "ix_integrations_proxy_id_proxy_key",
                table: "integrations");

            migrationBuilder.DropColumn(
                name: "paused",
                table: "integrations");

            migrationBuilder.DropColumn(
                name: "proxy_failed_at",
                table: "integrations");

            migrationBuilder.DropColumn(
                name: "proxy_failure_id",
                table: "integrations");

            migrationBuilder.DropColumn(
                name: "proxy_id",
                table: "integrations");

            migrationBuilder.DropColumn(
                name: "proxy_key",
                table: "integrations");

            migrationBuilder.DropColumn(
                name: "proxy_problem",
                table: "integrations");

            migrationBuilder.DropColumn(
                name: "proxy_snapshot_id",
                table: "integrations");

            migrationBuilder.DropColumn(
                name: "proxy_state",
                table: "integrations");

            migrationBuilder.DropColumn(
                name: "read_requested_at",
                table: "integrations");

            migrationBuilder.DropColumn(
                name: "proxy_id",
                table: "agent_enrollments");
        }
    }
}
