using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TopFeed.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// The status field moves from the TOPdesk integration (setting statusFieldId) to the TOPdesk mapping, where it is
    /// picked like the other special fields. A field already chosen on the mapping stays. The changed mapping makes the
    /// next TOPdesk read a full one.
    /// </summary>
    public partial class StatusFieldOnMapping : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                INSERT INTO settings (key, value_json, updated_at, updated_by)
                SELECT 'topdesk_mapping', jsonb_build_object('statusFieldId', old.f), now(), 'migration'
                FROM (SELECT trim(settings_json->>'statusFieldId') AS f FROM integrations
                      WHERE type = 'Topdesk' AND coalesce(trim(settings_json->>'statusFieldId'), '') NOT IN ('', '@status')
                      ORDER BY enabled DESC, use_fake, created_at LIMIT 1) old
                ON CONFLICT (key) DO UPDATE SET value_json = settings.value_json || EXCLUDED.value_json, updated_at = now()
                WHERE coalesce(settings.value_json->>'statusFieldId', '') = '';
                UPDATE integrations SET settings_json = settings_json - 'statusFieldId' WHERE type = 'Topdesk' AND settings_json ? 'statusFieldId';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                UPDATE integrations SET settings_json = settings_json || jsonb_build_object('statusFieldId', s.value_json->>'statusFieldId')
                FROM settings s WHERE s.key = 'topdesk_mapping' AND coalesce(s.value_json->>'statusFieldId', '') <> '' AND integrations.type = 'Topdesk';
                UPDATE settings SET value_json = value_json - 'statusFieldId' WHERE key = 'topdesk_mapping';
                """);
        }
    }
}
