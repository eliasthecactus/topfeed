using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TopFeed.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AgentEnrollment : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "agent_enrollments",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    agent_id = table.Column<string>(type: "text", nullable: false),
                    secret_hash = table.Column<string>(type: "text", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    hostname = table.Column<string>(type: "text", nullable: true),
                    serial = table.Column<string>(type: "text", nullable: true),
                    smbios_uuid = table.Column<string>(type: "text", nullable: true),
                    manufacturer = table.Column<string>(type: "text", nullable: true),
                    model = table.Column<string>(type: "text", nullable: true),
                    os_name = table.Column<string>(type: "text", nullable: true),
                    agent_version = table.Column<string>(type: "text", nullable: true),
                    remote_ip = table.Column<string>(type: "text", nullable: true),
                    requested_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_contact_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    decided_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    decided_by = table.Column<string>(type: "text", nullable: true),
                    decision_note = table.Column<string>(type: "text", nullable: true),
                    approved_via = table.Column<string>(type: "text", nullable: true),
                    warning = table.Column<string>(type: "text", nullable: true),
                    pending_payload_json = table.Column<string>(type: "jsonb", nullable: true),
                    preview_json = table.Column<string>(type: "jsonb", nullable: true),
                    create_asset_on_approval = table.Column<bool>(type: "boolean", nullable: false),
                    asset_created = table.Column<bool>(type: "boolean", nullable: false),
                    asset_planned_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_agent_enrollments", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_agent_enrollments_agent_id_secret_hash",
                table: "agent_enrollments",
                columns: new[] { "agent_id", "secret_hash" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_agent_enrollments_status",
                table: "agent_enrollments",
                column: "status");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "agent_enrollments");
        }
    }
}
