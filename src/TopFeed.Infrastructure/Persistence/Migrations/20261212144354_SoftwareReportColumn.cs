using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TopFeed.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class SoftwareReportColumn : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "software_json",
                table: "source_records",
                type: "jsonb",
                nullable: true);

            // The software report moves out of the record's JSON into its own column ("software" is the name the
            // serializer writes; a record without a report has no such key). The content hash covers the record with
            // its report and stays as it is, so the next pull sees these records as unchanged.
            migrationBuilder.Sql("""
                UPDATE source_records
                SET software_json = normalized_json -> 'software', normalized_json = normalized_json - 'software'
                WHERE jsonb_typeof(normalized_json -> 'software') = 'object';
                """);
            migrationBuilder.Sql("""
                UPDATE source_records SET normalized_json = normalized_json - 'software' WHERE normalized_json ? 'software';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                UPDATE source_records
                SET normalized_json = normalized_json || jsonb_build_object('software', software_json)
                WHERE software_json IS NOT NULL;
                """);

            migrationBuilder.DropColumn(
                name: "software_json",
                table: "source_records");
        }
    }
}
