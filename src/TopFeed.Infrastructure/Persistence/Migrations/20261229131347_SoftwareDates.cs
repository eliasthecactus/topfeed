using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TopFeed.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class SoftwareDates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // What is in the table now was there before TopFeed kept a date: "before today" for all of it.
            migrationBuilder.AddColumn<bool>(
                name: "already_there",
                table: "device_software",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "first_reported_at",
                table: "device_software",
                type: "timestamp with time zone",
                nullable: false,
                defaultValueSql: "now()");

            migrationBuilder.AddColumn<DateOnly>(
                name: "installed_on",
                table: "device_software",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "installed_on",
                table: "cluster_software",
                type: "date",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "already_there",
                table: "device_software");

            migrationBuilder.DropColumn(
                name: "first_reported_at",
                table: "device_software");

            migrationBuilder.DropColumn(
                name: "installed_on",
                table: "device_software");

            migrationBuilder.DropColumn(
                name: "installed_on",
                table: "cluster_software");
        }
    }
}
