using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TopFeed.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class NetworkGridPerAdapter : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The network list on an asset has one row per adapter now, no longer one per adapter and source. The next run
            // compares the list of every device that has one and writes it where it differs.
            migrationBuilder.Sql("UPDATE devices SET dirty = true, dirty_reason = COALESCE(dirty_reason, 'one row per network adapter') WHERE network_grid_hash IS NOT NULL;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Nothing to undo: no table changed.
        }
    }
}
