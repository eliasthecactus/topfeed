using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TopFeed.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InventoryNews : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "news_json",
                table: "dns_zones",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "already_there",
                table: "devices",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "version_already_there",
                table: "device_software",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateIndex(
                name: "ix_device_software_first_reported_at",
                table: "device_software",
                column: "first_reported_at",
                filter: "not already_there");

            // The assets of the first read of each template, and the versions nobody can tell any more how long they are there.
            migrationBuilder.Sql("""
                update devices d set already_there = true
                from (select topdesk_template_id, min(created_at) as first from devices group by topdesk_template_id) t
                where d.topdesk_template_id is not distinct from t.topdesk_template_id and d.created_at = t.first;
                update device_software set version_already_there = true where already_there;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_device_software_first_reported_at",
                table: "device_software");

            migrationBuilder.DropColumn(
                name: "news_json",
                table: "dns_zones");

            migrationBuilder.DropColumn(
                name: "already_there",
                table: "devices");

            migrationBuilder.DropColumn(
                name: "version_already_there",
                table: "device_software");
        }
    }
}
