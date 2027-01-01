using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TopFeed.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class DnsNames : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "dns_complete",
                table: "proxy_snapshots",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "dns_parts",
                table: "proxy_snapshots",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "dns_names_json",
                table: "devices",
                type: "jsonb",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "dns_zones",
                columns: table => new
                {
                    integration_id = table.Column<string>(type: "text", nullable: false),
                    zone = table.Column<string>(type: "text", nullable: false),
                    entries_json = table.Column<string>(type: "jsonb", nullable: false),
                    read_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_dns_zones", x => new { x.integration_id, x.zone });
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "dns_zones");

            migrationBuilder.DropColumn(
                name: "dns_complete",
                table: "proxy_snapshots");

            migrationBuilder.DropColumn(
                name: "dns_parts",
                table: "proxy_snapshots");

            migrationBuilder.DropColumn(
                name: "dns_names_json",
                table: "devices");
        }
    }
}
