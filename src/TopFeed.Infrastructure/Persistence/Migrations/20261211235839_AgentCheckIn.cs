using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TopFeed.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AgentCheckIn : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "fast_until",
                table: "agent_enrollments",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "last_check_in_at",
                table: "agent_enrollments",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "last_report_at",
                table: "agent_enrollments",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "last_server_url",
                table: "agent_enrollments",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "report_requested_at",
                table: "agent_enrollments",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "report_requested_by",
                table: "agent_enrollments",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "update_requested_at",
                table: "agent_enrollments",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "fast_until",
                table: "agent_enrollments");

            migrationBuilder.DropColumn(
                name: "last_check_in_at",
                table: "agent_enrollments");

            migrationBuilder.DropColumn(
                name: "last_report_at",
                table: "agent_enrollments");

            migrationBuilder.DropColumn(
                name: "last_server_url",
                table: "agent_enrollments");

            migrationBuilder.DropColumn(
                name: "report_requested_at",
                table: "agent_enrollments");

            migrationBuilder.DropColumn(
                name: "report_requested_by",
                table: "agent_enrollments");

            migrationBuilder.DropColumn(
                name: "update_requested_at",
                table: "agent_enrollments");
        }
    }
}
