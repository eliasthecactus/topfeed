using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TopFeed.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AlertSentChannels : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "sent_channels",
                table: "alerts",
                type: "text",
                nullable: true);

            // Matching and hardware alerts are now keyed by the integration instead of the source type (two integrations
            // of one type no longer share alerts). Rewrite the keys of existing alerts, so an update does not resolve them
            // all and raise them again as new (losing acknowledgements and sending every one of them once more).
            migrationBuilder.Sql("""
                UPDATE alerts a
                SET dedup_key = k.kind || ':' || r.integration_id || ':' || r.record_id
                                || substr(a.dedup_key, length(k.kind || ':' || r.source || ':' || r.record_id) + 1)
                FROM source_records r, (VALUES ('conflict'), ('hostname'), ('hardware')) AS k(kind)
                WHERE r.integration_id <> r.source
                  AND (a.dedup_key = k.kind || ':' || r.source || ':' || r.record_id
                       OR (k.kind = 'hardware' AND starts_with(a.dedup_key, 'hardware:' || r.source || ':' || r.record_id || ':')))
                  AND NOT EXISTS (SELECT 1 FROM alerts b WHERE b.dedup_key = k.kind || ':' || r.integration_id || ':' || r.record_id
                                  || substr(a.dedup_key, length(k.kind || ':' || r.source || ':' || r.record_id) + 1));
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "sent_channels",
                table: "alerts");
        }
    }
}
