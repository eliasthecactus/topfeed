using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TopFeed.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class Dashboards : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropPrimaryKey(
                name: "pk_trend_counts",
                table: "trend_counts");

            migrationBuilder.AddColumn<string>(
                name: "template",
                table: "trend_counts",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddPrimaryKey(
                name: "pk_trend_counts",
                table: "trend_counts",
                columns: new[] { "day", "measure", "value", "template" });

            migrationBuilder.CreateTable(
                name: "dashboard_links",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    dashboard_ids = table.Column<List<Guid>>(type: "uuid[]", nullable: false),
                    seconds = table.Column<int>(type: "integer", nullable: false),
                    dark = table.Column<bool>(type: "boolean", nullable: false),
                    token_hash = table.Column<string>(type: "text", nullable: false),
                    prefix = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_used_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_dashboard_links", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "dashboards",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    config_json = table.Column<string>(type: "jsonb", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_dashboards", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_dashboard_links_prefix",
                table: "dashboard_links",
                column: "prefix");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "dashboard_links");

            migrationBuilder.DropTable(
                name: "dashboards");

            // The numbers per template would be the same row as those of all devices.
            migrationBuilder.Sql("delete from trend_counts where template <> '';");

            migrationBuilder.DropPrimaryKey(
                name: "pk_trend_counts",
                table: "trend_counts");

            migrationBuilder.DropColumn(
                name: "template",
                table: "trend_counts");

            migrationBuilder.AddPrimaryKey(
                name: "pk_trend_counts",
                table: "trend_counts",
                columns: new[] { "day", "measure", "value" });
        }
    }
}
