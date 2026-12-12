using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace TopFeed.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PendingChanges : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "asset_planned_at",
                table: "agent_enrollments");

            migrationBuilder.CreateTable(
                name: "pending_changes",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    key = table.Column<string>(type: "text", nullable: false),
                    scope = table.Column<string>(type: "text", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    target = table.Column<string>(type: "text", nullable: false),
                    summary = table.Column<string>(type: "text", nullable: false),
                    before = table.Column<string>(type: "text", nullable: true),
                    after = table.Column<string>(type: "text", nullable: true),
                    reason = table.Column<string>(type: "text", nullable: true),
                    device_id = table.Column<Guid>(type: "uuid", nullable: true),
                    causing_integrations = table.Column<string>(type: "text", nullable: true),
                    state = table.Column<string>(type: "text", nullable: false),
                    error = table.Column<string>(type: "text", nullable: true),
                    since = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    checked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_pending_changes", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_pending_changes_device_id",
                table: "pending_changes",
                column: "device_id");

            migrationBuilder.CreateIndex(
                name: "ix_pending_changes_key",
                table: "pending_changes",
                column: "key",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_pending_changes_scope",
                table: "pending_changes",
                column: "scope");

            // The pending list is filled by merging: merge every device once so the first run lists all of them.
            migrationBuilder.Sql("UPDATE devices SET dirty = true, dirty_reason = COALESCE(dirty_reason, 'pending changes list') WHERE NOT dirty;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "pending_changes");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "asset_planned_at",
                table: "agent_enrollments",
                type: "timestamp with time zone",
                nullable: true);
        }
    }
}
