using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TopFeed.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AgentSwitches : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "allows_extensions",
                table: "agent_enrollments",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "allows_update",
                table: "agent_enrollments",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "platform",
                table: "agent_enrollments",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "allows_extensions",
                table: "agent_enrollments");

            migrationBuilder.DropColumn(
                name: "allows_update",
                table: "agent_enrollments");

            migrationBuilder.DropColumn(
                name: "platform",
                table: "agent_enrollments");
        }
    }
}
