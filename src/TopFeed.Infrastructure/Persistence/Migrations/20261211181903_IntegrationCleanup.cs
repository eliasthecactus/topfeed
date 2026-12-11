using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TopFeed.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// Integration rules introduced with 0.2:
    /// - Integrations of the former type "Smtp" are removed. They never synced anything (the mail server is configured on
    ///   the Notifications page), and the type no longer exists.
    /// - The push agent integration gets the fixed ID "push-agent", under which agent data has always been stored. With
    ///   another ID its dry run switch did not apply to agent data.
    /// </summary>
    public partial class IntegrationCleanup : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DELETE FROM integrations WHERE type = 'Smtp';");
            migrationBuilder.Sql("""
                UPDATE integrations SET id = 'push-agent'
                WHERE id = (SELECT id FROM integrations WHERE type = 'PushAgent' ORDER BY enabled DESC, created_at LIMIT 1)
                  AND id <> 'push-agent'
                  AND NOT EXISTS (SELECT 1 FROM integrations WHERE id = 'push-agent');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Nothing to restore: the entries held no settings that were used.
        }
    }
}
