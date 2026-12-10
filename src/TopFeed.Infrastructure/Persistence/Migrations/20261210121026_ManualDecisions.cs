using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TopFeed.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ManualDecisions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "manual_identity_hash",
                table: "source_records",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "identity_hash",
                table: "match_candidates",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "manual_identity_hash",
                table: "source_records");

            migrationBuilder.DropColumn(
                name: "identity_hash",
                table: "match_candidates");
        }
    }
}
