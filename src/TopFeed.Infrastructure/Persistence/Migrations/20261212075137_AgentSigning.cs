using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TopFeed.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AgentSigning : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "signing_key_id",
                table: "agent_enrollments",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "update_mode",
                table: "agent_enrollments",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "signing_key_id",
                table: "agent_enrollments");

            migrationBuilder.DropColumn(
                name: "update_mode",
                table: "agent_enrollments");
        }
    }
}
