using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace TopFeed.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class Initial : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "alerts",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    type = table.Column<string>(type: "text", nullable: false),
                    dedup_key = table.Column<string>(type: "text", nullable: false),
                    title = table.Column<string>(type: "text", nullable: false),
                    details = table.Column<string>(type: "text", nullable: false),
                    device_id = table.Column<Guid>(type: "uuid", nullable: true),
                    status = table.Column<string>(type: "text", nullable: false),
                    occurrence_count = table.Column<int>(type: "integer", nullable: false),
                    first_raised_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_raised_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_sent_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    resolved_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    suppressed_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    topdesk_incident_id = table.Column<string>(type: "text", nullable: true),
                    baseline = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_alerts", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "api_keys",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    key_hash = table.Column<string>(type: "text", nullable: false),
                    prefix = table.Column<string>(type: "text", nullable: false),
                    scope = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_used_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    revoked = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_api_keys", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "config_audit",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    user = table.Column<string>(type: "text", nullable: false),
                    area = table.Column<string>(type: "text", nullable: false),
                    key = table.Column<string>(type: "text", nullable: false),
                    old_value = table.Column<string>(type: "text", nullable: true),
                    new_value = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_config_audit", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "device_software",
                columns: table => new
                {
                    device_id = table.Column<Guid>(type: "uuid", nullable: false),
                    version_id = table.Column<Guid>(type: "uuid", nullable: false),
                    source = table.Column<string>(type: "text", nullable: false),
                    last_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_device_software", x => new { x.device_id, x.version_id });
                });

            migrationBuilder.CreateTable(
                name: "devices",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    topdesk_asset_id = table.Column<string>(type: "text", nullable: false),
                    topdesk_name = table.Column<string>(type: "text", nullable: false),
                    topdesk_template_id = table.Column<string>(type: "text", nullable: true),
                    template_kind = table.Column<string>(type: "text", nullable: false),
                    topdesk_status = table.Column<string>(type: "text", nullable: true),
                    topdesk_archived = table.Column<bool>(type: "boolean", nullable: false),
                    ignore_dynamic_sync = table.Column<bool>(type: "boolean", nullable: false),
                    suppress_alerts_until = table.Column<DateOnly>(type: "date", nullable: true),
                    topdesk_fields_json = table.Column<string>(type: "jsonb", nullable: false),
                    topdesk_read_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    server_type = table.Column<string>(type: "text", nullable: false),
                    server_role = table.Column<string>(type: "text", nullable: false),
                    device_class = table.Column<string>(type: "text", nullable: false),
                    activity_state = table.Column<string>(type: "text", nullable: false),
                    last_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_strong_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    merged_json = table.Column<string>(type: "jsonb", nullable: false),
                    merged_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    dirty = table.Column<bool>(type: "boolean", nullable: false),
                    dirty_reason = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_devices", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "field_history",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    device_id = table.Column<Guid>(type: "uuid", nullable: false),
                    field_key = table.Column<string>(type: "text", nullable: false),
                    old_value = table.Column<string>(type: "text", nullable: true),
                    new_value = table.Column<string>(type: "text", nullable: true),
                    source = table.Column<string>(type: "text", nullable: true),
                    reason = table.Column<string>(type: "text", nullable: true),
                    at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_field_history", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "ingest_queue",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    agent_id = table.Column<string>(type: "text", nullable: false),
                    collected_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    received_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    payload_json = table.Column<string>(type: "jsonb", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    attempts = table.Column<int>(type: "integer", nullable: false),
                    last_error = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_ingest_queue", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "integrations",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    type = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    enabled = table.Column<bool>(type: "boolean", nullable: false),
                    dry_run = table.Column<bool>(type: "boolean", nullable: false),
                    use_fake = table.Column<bool>(type: "boolean", nullable: false),
                    interval_minutes = table.Column<int>(type: "integer", nullable: false),
                    settings_json = table.Column<string>(type: "jsonb", nullable: false),
                    secrets_protected = table.Column<string>(type: "text", nullable: true),
                    last_run_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_success_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_error = table.Column<string>(type: "text", nullable: true),
                    last_record_count = table.Column<int>(type: "integer", nullable: true),
                    consecutive_failures = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_integrations", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "mac_entries",
                columns: table => new
                {
                    mac = table.Column<string>(type: "text", nullable: false),
                    device_id = table.Column<Guid>(type: "uuid", nullable: false),
                    first_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    cleared_shared = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_mac_entries", x => new { x.mac, x.device_id });
                });

            migrationBuilder.CreateTable(
                name: "match_candidates",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    source_record_entity_id = table.Column<Guid>(type: "uuid", nullable: false),
                    outcome = table.Column<string>(type: "text", nullable: false),
                    reason = table.Column<string>(type: "text", nullable: true),
                    candidates_json = table.Column<string>(type: "jsonb", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    resolved_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    resolved_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_match_candidates", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "planned_actions",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    run_id = table.Column<Guid>(type: "uuid", nullable: true),
                    kind = table.Column<string>(type: "text", nullable: false),
                    target = table.Column<string>(type: "text", nullable: false),
                    summary = table.Column<string>(type: "text", nullable: false),
                    before = table.Column<string>(type: "text", nullable: true),
                    after = table.Column<string>(type: "text", nullable: true),
                    reason = table.Column<string>(type: "text", nullable: true),
                    device_id = table.Column<Guid>(type: "uuid", nullable: true),
                    status = table.Column<string>(type: "text", nullable: false),
                    error = table.Column<string>(type: "text", nullable: true),
                    causing_integrations = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_planned_actions", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "pushed_state",
                columns: table => new
                {
                    topdesk_asset_id = table.Column<string>(type: "text", nullable: false),
                    field_id = table.Column<string>(type: "text", nullable: false),
                    value = table.Column<string>(type: "text", nullable: true),
                    pushed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_pushed_state", x => new { x.topdesk_asset_id, x.field_id });
                });

            migrationBuilder.CreateTable(
                name: "relations",
                columns: table => new
                {
                    child_device_id = table.Column<Guid>(type: "uuid", nullable: false),
                    parent_device_id = table.Column<Guid>(type: "uuid", nullable: true),
                    parent_host_record_id = table.Column<string>(type: "text", nullable: true),
                    cluster = table.Column<string>(type: "text", nullable: true),
                    placement_since = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    linked_parent_topdesk_id = table.Column<string>(type: "text", nullable: true),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_relations", x => x.child_device_id);
                });

            migrationBuilder.CreateTable(
                name: "settings",
                columns: table => new
                {
                    key = table.Column<string>(type: "text", nullable: false),
                    value_json = table.Column<string>(type: "jsonb", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_settings", x => x.key);
                });

            migrationBuilder.CreateTable(
                name: "software_products",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    product_key = table.Column<string>(type: "text", nullable: false),
                    display_name = table.Column<string>(type: "text", nullable: false),
                    publisher = table.Column<string>(type: "text", nullable: true),
                    excluded = table.Column<bool>(type: "boolean", nullable: false),
                    granularity = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_software_products", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "software_versions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    product_id = table.Column<Guid>(type: "uuid", nullable: false),
                    version = table.Column<string>(type: "text", nullable: false),
                    topdesk_asset_id = table.Column<string>(type: "text", nullable: true),
                    grid_hash = table.Column<string>(type: "text", nullable: true),
                    install_count = table.Column<int>(type: "integer", nullable: false),
                    empty_since = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    status = table.Column<string>(type: "text", nullable: false),
                    sources_csv = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_software_versions", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "source_records",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    integration_id = table.Column<string>(type: "text", nullable: false),
                    source = table.Column<string>(type: "text", nullable: false),
                    record_id = table.Column<string>(type: "text", nullable: false),
                    device_id = table.Column<Guid>(type: "uuid", nullable: true),
                    cluster_id = table.Column<Guid>(type: "uuid", nullable: true),
                    match_outcome = table.Column<string>(type: "text", nullable: true),
                    match_method = table.Column<string>(type: "text", nullable: true),
                    match_confidence = table.Column<int>(type: "integer", nullable: true),
                    match_reason = table.Column<string>(type: "text", nullable: true),
                    match_evidence_json = table.Column<string>(type: "jsonb", nullable: true),
                    is_weak_link = table.Column<bool>(type: "boolean", nullable: false),
                    bound_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    bound_by = table.Column<string>(type: "text", nullable: true),
                    last_validated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    needs_match = table.Column<bool>(type: "boolean", nullable: false),
                    needs_revalidation = table.Column<bool>(type: "boolean", nullable: false),
                    hardware_changed = table.Column<bool>(type: "boolean", nullable: false),
                    hostname = table.Column<string>(type: "text", nullable: true),
                    serial = table.Column<string>(type: "text", nullable: true),
                    manufacturer = table.Column<string>(type: "text", nullable: true),
                    smbios_uuid = table.Column<string>(type: "text", nullable: true),
                    normalized_json = table.Column<string>(type: "jsonb", nullable: false),
                    content_hash = table.Column<string>(type: "text", nullable: false),
                    identity_history_json = table.Column<string>(type: "jsonb", nullable: false),
                    first_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_received_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    is_disabled = table.Column<bool>(type: "boolean", nullable: false),
                    is_hidden = table.Column<bool>(type: "boolean", nullable: false),
                    is_deleted = table.Column<bool>(type: "boolean", nullable: false),
                    missing_runs = table.Column<int>(type: "integer", nullable: false),
                    superseded_by = table.Column<Guid>(type: "uuid", nullable: true),
                    identity_unstable = table.Column<bool>(type: "boolean", nullable: false),
                    ownership = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_source_records", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "sync_runs",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    job = table.Column<string>(type: "text", nullable: false),
                    integration_id = table.Column<string>(type: "text", nullable: true),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    finished_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    status = table.Column<string>(type: "text", nullable: false),
                    dry_run = table.Column<bool>(type: "boolean", nullable: false),
                    records_returned = table.Column<int>(type: "integer", nullable: false),
                    records_changed = table.Column<int>(type: "integer", nullable: false),
                    records_missing = table.Column<int>(type: "integer", nullable: false),
                    summary = table.Column<string>(type: "text", nullable: true),
                    error = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_sync_runs", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "unknown_clusters",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    cluster_key = table.Column<string>(type: "text", nullable: false),
                    hostname = table.Column<string>(type: "text", nullable: true),
                    serial = table.Column<string>(type: "text", nullable: true),
                    suggested_template = table.Column<string>(type: "text", nullable: true),
                    sources = table.Column<string>(type: "text", nullable: false),
                    details_json = table.Column<string>(type: "jsonb", nullable: false),
                    first_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    resolved = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_unknown_clusters", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_alerts_dedup_key",
                table: "alerts",
                column: "dedup_key",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_alerts_status_type",
                table: "alerts",
                columns: new[] { "status", "type" });

            migrationBuilder.CreateIndex(
                name: "ix_api_keys_prefix",
                table: "api_keys",
                column: "prefix");

            migrationBuilder.CreateIndex(
                name: "ix_device_software_version_id",
                table: "device_software",
                column: "version_id");

            migrationBuilder.CreateIndex(
                name: "ix_devices_dirty",
                table: "devices",
                column: "dirty",
                filter: "dirty");

            migrationBuilder.CreateIndex(
                name: "ix_devices_topdesk_asset_id",
                table: "devices",
                column: "topdesk_asset_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_field_history_device_id_at",
                table: "field_history",
                columns: new[] { "device_id", "at" });

            migrationBuilder.CreateIndex(
                name: "ix_ingest_queue_agent_id_collected_at",
                table: "ingest_queue",
                columns: new[] { "agent_id", "collected_at" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_ingest_queue_status",
                table: "ingest_queue",
                column: "status",
                filter: "status = 'pending'");

            migrationBuilder.CreateIndex(
                name: "ix_mac_entries_device_id",
                table: "mac_entries",
                column: "device_id");

            migrationBuilder.CreateIndex(
                name: "ix_match_candidates_source_record_entity_id",
                table: "match_candidates",
                column: "source_record_entity_id",
                unique: true,
                filter: "status = 'open'");

            migrationBuilder.CreateIndex(
                name: "ix_planned_actions_created_at",
                table: "planned_actions",
                column: "created_at");

            migrationBuilder.CreateIndex(
                name: "ix_planned_actions_run_id",
                table: "planned_actions",
                column: "run_id");

            migrationBuilder.CreateIndex(
                name: "ix_software_products_product_key",
                table: "software_products",
                column: "product_key",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_software_versions_product_id_version",
                table: "software_versions",
                columns: new[] { "product_id", "version" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_source_records_device_id",
                table: "source_records",
                column: "device_id");

            migrationBuilder.CreateIndex(
                name: "ix_source_records_hostname",
                table: "source_records",
                column: "hostname");

            migrationBuilder.CreateIndex(
                name: "ix_source_records_integration_id_record_id",
                table: "source_records",
                columns: new[] { "integration_id", "record_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_source_records_needs_match",
                table: "source_records",
                column: "needs_match",
                filter: "needs_match");

            migrationBuilder.CreateIndex(
                name: "ix_source_records_serial",
                table: "source_records",
                column: "serial");

            migrationBuilder.CreateIndex(
                name: "ix_sync_runs_started_at",
                table: "sync_runs",
                column: "started_at");

            migrationBuilder.CreateIndex(
                name: "ix_unknown_clusters_cluster_key",
                table: "unknown_clusters",
                column: "cluster_key",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "alerts");

            migrationBuilder.DropTable(
                name: "api_keys");

            migrationBuilder.DropTable(
                name: "config_audit");

            migrationBuilder.DropTable(
                name: "device_software");

            migrationBuilder.DropTable(
                name: "devices");

            migrationBuilder.DropTable(
                name: "field_history");

            migrationBuilder.DropTable(
                name: "ingest_queue");

            migrationBuilder.DropTable(
                name: "integrations");

            migrationBuilder.DropTable(
                name: "mac_entries");

            migrationBuilder.DropTable(
                name: "match_candidates");

            migrationBuilder.DropTable(
                name: "planned_actions");

            migrationBuilder.DropTable(
                name: "pushed_state");

            migrationBuilder.DropTable(
                name: "relations");

            migrationBuilder.DropTable(
                name: "settings");

            migrationBuilder.DropTable(
                name: "software_products");

            migrationBuilder.DropTable(
                name: "software_versions");

            migrationBuilder.DropTable(
                name: "source_records");

            migrationBuilder.DropTable(
                name: "sync_runs");

            migrationBuilder.DropTable(
                name: "unknown_clusters");
        }
    }
}
