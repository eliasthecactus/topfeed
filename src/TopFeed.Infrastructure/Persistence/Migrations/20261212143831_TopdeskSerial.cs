using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TopFeed.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class TopdeskSerial : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "topdesk_serial",
                table: "devices",
                type: "text",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_devices_topdesk_serial",
                table: "devices",
                column: "topdesk_serial");

            // Existing devices have no value yet (null: not computed). The next TOPdesk read is made a full one, also
            // with incremental reads, and fills it; until then the lookup falls back to reading the asset fields.
            migrationBuilder.Sql("DELETE FROM settings WHERE key = 'topdesk_read_cursor';");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DELETE FROM settings WHERE key = 'topdesk_serial_basis';");

            migrationBuilder.DropIndex(
                name: "ix_devices_topdesk_serial",
                table: "devices");

            migrationBuilder.DropColumn(
                name: "topdesk_serial",
                table: "devices");
        }
    }
}
