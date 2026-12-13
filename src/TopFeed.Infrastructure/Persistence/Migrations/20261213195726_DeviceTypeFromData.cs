using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TopFeed.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class DeviceTypeFromData : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.RenameColumn(
                name: "template_kind",
                table: "devices",
                newName: "device_type");

            // The column held the type of the template the asset is in; it now holds what the data say. Every device is
            // merged again in the next run, which sets it.
            migrationBuilder.Sql("UPDATE devices SET dirty = true, dirty_reason = COALESCE(dirty_reason, 'type from data');");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.RenameColumn(
                name: "device_type",
                table: "devices",
                newName: "template_kind");
        }
    }
}
