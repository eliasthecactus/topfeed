using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TopFeed.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ScaleIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "ix_unknown_clusters_resolved",
                table: "unknown_clusters",
                column: "resolved",
                filter: "not resolved");

            migrationBuilder.CreateIndex(
                name: "ix_sync_runs_finished_at",
                table: "sync_runs",
                column: "finished_at");

            migrationBuilder.CreateIndex(
                name: "ix_source_records_cluster_id",
                table: "source_records",
                column: "cluster_id",
                filter: "cluster_id is not null");

            migrationBuilder.CreateIndex(
                name: "ix_source_records_hardware_changed",
                table: "source_records",
                column: "hardware_changed",
                filter: "hardware_changed");

            migrationBuilder.CreateIndex(
                name: "ix_source_records_match_outcome",
                table: "source_records",
                column: "match_outcome");

            migrationBuilder.CreateIndex(
                name: "ix_source_records_smbios_uuid",
                table: "source_records",
                column: "smbios_uuid",
                filter: "smbios_uuid is not null");

            migrationBuilder.CreateIndex(
                name: "ix_source_records_superseded_by",
                table: "source_records",
                column: "superseded_by",
                filter: "superseded_by is not null");

            migrationBuilder.CreateIndex(
                name: "ix_relations_parent_device_id",
                table: "relations",
                column: "parent_device_id",
                filter: "parent_device_id is not null");

            migrationBuilder.CreateIndex(
                name: "ix_planned_actions_device_id_created_at",
                table: "planned_actions",
                columns: new[] { "device_id", "created_at" },
                filter: "device_id is not null");

            migrationBuilder.CreateIndex(
                name: "ix_match_candidates_source_record_entity_id_status",
                table: "match_candidates",
                columns: new[] { "source_record_entity_id", "status" });

            migrationBuilder.CreateIndex(
                name: "ix_field_history_at",
                table: "field_history",
                column: "at");

            migrationBuilder.CreateIndex(
                name: "ix_alerts_device_id",
                table: "alerts",
                column: "device_id",
                filter: "device_id is not null");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_unknown_clusters_resolved",
                table: "unknown_clusters");

            migrationBuilder.DropIndex(
                name: "ix_sync_runs_finished_at",
                table: "sync_runs");

            migrationBuilder.DropIndex(
                name: "ix_source_records_cluster_id",
                table: "source_records");

            migrationBuilder.DropIndex(
                name: "ix_source_records_hardware_changed",
                table: "source_records");

            migrationBuilder.DropIndex(
                name: "ix_source_records_match_outcome",
                table: "source_records");

            migrationBuilder.DropIndex(
                name: "ix_source_records_smbios_uuid",
                table: "source_records");

            migrationBuilder.DropIndex(
                name: "ix_source_records_superseded_by",
                table: "source_records");

            migrationBuilder.DropIndex(
                name: "ix_relations_parent_device_id",
                table: "relations");

            migrationBuilder.DropIndex(
                name: "ix_planned_actions_device_id_created_at",
                table: "planned_actions");

            migrationBuilder.DropIndex(
                name: "ix_match_candidates_source_record_entity_id_status",
                table: "match_candidates");

            migrationBuilder.DropIndex(
                name: "ix_field_history_at",
                table: "field_history");

            migrationBuilder.DropIndex(
                name: "ix_alerts_device_id",
                table: "alerts");
        }
    }
}
