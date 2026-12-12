using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TopFeed.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ForeignKeys : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Rows that point to a row that no longer exists would make the keys fail. Clean them up first, the same
            // way the key will handle a delete from now on: history and links lose the reference, data that only
            // belongs to the missing row goes with it.

            // A product with versions is never deleted, but if one is missing, a placeholder keeps its versions and
            // the TOPdesk software assets they carry.
            migrationBuilder.Sql("""
                INSERT INTO software_products (id, product_key, display_name, publisher, excluded, created_at)
                SELECT DISTINCT v.product_id, 'restored:' || v.product_id, 'Unknown product (restored)', NULL, FALSE, now()
                FROM software_versions v
                WHERE NOT EXISTS (SELECT 1 FROM software_products p WHERE p.id = v.product_id);
                """);

            // Records of a missing device are unlinked as when a TOPdesk asset is deleted (DeviceProcessor).
            migrationBuilder.Sql("""
                UPDATE source_records r
                SET device_id = NULL, match_outcome = 'Unmatched', match_method = NULL, match_confidence = NULL,
                    match_reason = 'TOPdesk asset deleted', manual_identity_hash = NULL, superseded_by = NULL,
                    is_weak_link = FALSE, needs_revalidation = FALSE, hardware_changed = FALSE, needs_match = NOT r.is_deleted
                WHERE r.device_id IS NOT NULL AND NOT EXISTS (SELECT 1 FROM devices d WHERE d.id = r.device_id);
                """);
            // The next run builds the unknown clusters again.
            migrationBuilder.Sql("""
                UPDATE source_records r SET cluster_id = NULL, needs_match = NOT r.is_deleted
                WHERE r.cluster_id IS NOT NULL AND NOT EXISTS (SELECT 1 FROM unknown_clusters c WHERE c.id = r.cluster_id);
                """);
            migrationBuilder.Sql("""
                UPDATE source_records r SET superseded_by = NULL
                WHERE r.superseded_by IS NOT NULL AND NOT EXISTS (SELECT 1 FROM source_records s WHERE s.id = r.superseded_by);
                """);
            migrationBuilder.Sql("""
                UPDATE relations r SET parent_device_id = NULL, linked_parent_topdesk_id = NULL
                WHERE r.parent_device_id IS NOT NULL AND NOT EXISTS (SELECT 1 FROM devices d WHERE d.id = r.parent_device_id);
                """);
            migrationBuilder.Sql("""
                UPDATE alerts a SET device_id = NULL
                WHERE a.device_id IS NOT NULL AND NOT EXISTS (SELECT 1 FROM devices d WHERE d.id = a.device_id);
                """);
            migrationBuilder.Sql("""
                UPDATE planned_actions a SET device_id = NULL
                WHERE a.device_id IS NOT NULL AND NOT EXISTS (SELECT 1 FROM devices d WHERE d.id = a.device_id);
                """);
            migrationBuilder.Sql("""
                UPDATE planned_actions a SET run_id = NULL
                WHERE a.run_id IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sync_runs s WHERE s.id = a.run_id);
                """);

            migrationBuilder.Sql("""
                DELETE FROM mac_entries m WHERE NOT EXISTS (SELECT 1 FROM devices d WHERE d.id = m.device_id);
                DELETE FROM field_history h WHERE NOT EXISTS (SELECT 1 FROM devices d WHERE d.id = h.device_id);
                DELETE FROM relations r WHERE NOT EXISTS (SELECT 1 FROM devices d WHERE d.id = r.child_device_id);
                DELETE FROM pending_changes p
                WHERE p.device_id IS NOT NULL AND NOT EXISTS (SELECT 1 FROM devices d WHERE d.id = p.device_id);
                DELETE FROM device_software s
                WHERE NOT EXISTS (SELECT 1 FROM devices d WHERE d.id = s.device_id)
                   OR NOT EXISTS (SELECT 1 FROM software_versions v WHERE v.id = s.version_id);
                DELETE FROM cluster_software s
                WHERE NOT EXISTS (SELECT 1 FROM unknown_clusters c WHERE c.id = s.cluster_id)
                   OR NOT EXISTS (SELECT 1 FROM software_versions v WHERE v.id = s.version_id);
                DELETE FROM match_candidates c WHERE NOT EXISTS (SELECT 1 FROM source_records r WHERE r.id = c.source_record_entity_id);
                """);

            migrationBuilder.AddForeignKey(
                name: "fk_alerts_devices_device_id",
                table: "alerts",
                column: "device_id",
                principalTable: "devices",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "fk_cluster_software_software_versions_version_id",
                table: "cluster_software",
                column: "version_id",
                principalTable: "software_versions",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_cluster_software_unknown_clusters_cluster_id",
                table: "cluster_software",
                column: "cluster_id",
                principalTable: "unknown_clusters",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_device_software_devices_device_id",
                table: "device_software",
                column: "device_id",
                principalTable: "devices",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_device_software_software_versions_version_id",
                table: "device_software",
                column: "version_id",
                principalTable: "software_versions",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_field_history_devices_device_id",
                table: "field_history",
                column: "device_id",
                principalTable: "devices",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_mac_entries_devices_device_id",
                table: "mac_entries",
                column: "device_id",
                principalTable: "devices",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_match_candidates_source_records_source_record_entity_id",
                table: "match_candidates",
                column: "source_record_entity_id",
                principalTable: "source_records",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_pending_changes_devices_device_id",
                table: "pending_changes",
                column: "device_id",
                principalTable: "devices",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_planned_actions_devices_device_id",
                table: "planned_actions",
                column: "device_id",
                principalTable: "devices",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "fk_planned_actions_sync_runs_run_id",
                table: "planned_actions",
                column: "run_id",
                principalTable: "sync_runs",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "fk_relations_devices_child_device_id",
                table: "relations",
                column: "child_device_id",
                principalTable: "devices",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_relations_devices_parent_device_id",
                table: "relations",
                column: "parent_device_id",
                principalTable: "devices",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "fk_software_versions_software_products_product_id",
                table: "software_versions",
                column: "product_id",
                principalTable: "software_products",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_source_records_devices_device_id",
                table: "source_records",
                column: "device_id",
                principalTable: "devices",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "fk_source_records_source_records_superseded_by",
                table: "source_records",
                column: "superseded_by",
                principalTable: "source_records",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "fk_source_records_unknown_clusters_cluster_id",
                table: "source_records",
                column: "cluster_id",
                principalTable: "unknown_clusters",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_alerts_devices_device_id",
                table: "alerts");

            migrationBuilder.DropForeignKey(
                name: "fk_cluster_software_software_versions_version_id",
                table: "cluster_software");

            migrationBuilder.DropForeignKey(
                name: "fk_cluster_software_unknown_clusters_cluster_id",
                table: "cluster_software");

            migrationBuilder.DropForeignKey(
                name: "fk_device_software_devices_device_id",
                table: "device_software");

            migrationBuilder.DropForeignKey(
                name: "fk_device_software_software_versions_version_id",
                table: "device_software");

            migrationBuilder.DropForeignKey(
                name: "fk_field_history_devices_device_id",
                table: "field_history");

            migrationBuilder.DropForeignKey(
                name: "fk_mac_entries_devices_device_id",
                table: "mac_entries");

            migrationBuilder.DropForeignKey(
                name: "fk_match_candidates_source_records_source_record_entity_id",
                table: "match_candidates");

            migrationBuilder.DropForeignKey(
                name: "fk_pending_changes_devices_device_id",
                table: "pending_changes");

            migrationBuilder.DropForeignKey(
                name: "fk_planned_actions_devices_device_id",
                table: "planned_actions");

            migrationBuilder.DropForeignKey(
                name: "fk_planned_actions_sync_runs_run_id",
                table: "planned_actions");

            migrationBuilder.DropForeignKey(
                name: "fk_relations_devices_child_device_id",
                table: "relations");

            migrationBuilder.DropForeignKey(
                name: "fk_relations_devices_parent_device_id",
                table: "relations");

            migrationBuilder.DropForeignKey(
                name: "fk_software_versions_software_products_product_id",
                table: "software_versions");

            migrationBuilder.DropForeignKey(
                name: "fk_source_records_devices_device_id",
                table: "source_records");

            migrationBuilder.DropForeignKey(
                name: "fk_source_records_source_records_superseded_by",
                table: "source_records");

            migrationBuilder.DropForeignKey(
                name: "fk_source_records_unknown_clusters_cluster_id",
                table: "source_records");
        }
    }
}
