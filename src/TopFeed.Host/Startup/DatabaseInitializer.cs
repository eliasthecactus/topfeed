using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using Microsoft.EntityFrameworkCore;

namespace TopFeed.Host.Startup;

/// <summary>Applies migrations (after a backup, see <see cref="MigrationBackup"/>) and, in demo mode, seeds fake integrations (all in dry run).</summary>
public static class DatabaseInitializer
{
    private const long MigrationLockKey = 0x54_4F_50_46_45_45_4D; // "TOPFEEM"

    public static async Task InitializeAsync(IServiceProvider services, IConfiguration config, ILogger log)
    {
        var factory = services.GetRequiredService<IDbContextFactory<TopFeedDbContext>>();
        await using (var db = await factory.CreateDbContextAsync())
        {
            // Serialize concurrent container startups with a PostgreSQL advisory lock so MigrateAsync never races.
            await using var lockConn = new Npgsql.NpgsqlConnection(db.Database.GetConnectionString()!);
            await lockConn.OpenAsync();
            await using (var acquire = new Npgsql.NpgsqlCommand("select pg_advisory_lock(@k)", lockConn))
            {
                acquire.Parameters.AddWithValue("k", MigrationLockKey);
                await acquire.ExecuteNonQueryAsync();
            }
            try
            {
                // A new database has nothing to back up; one without pending migrations is not changed.
                var pending = (await db.Database.GetPendingMigrationsAsync()).Count();
                if (pending > 0 && (await db.Database.GetAppliedMigrationsAsync()).Any())
                    await MigrationBackup.RunAsync(db.Database.GetConnectionString()!, pending, config, log);
                await db.Database.MigrateAsync();
            }
            finally
            {
                try
                {
                    await using var release = new Npgsql.NpgsqlCommand("select pg_advisory_unlock(@k)", lockConn);
                    release.Parameters.AddWithValue("k", MigrationLockKey);
                    await release.ExecuteNonQueryAsync();
                }
                catch (Exception ex) { log.LogWarning(ex, "Releasing the migration lock failed; it is released when the connection closes"); }
            }
        }

        if (!config.GetValue("Seed:Demo", false)) return;
        var store = services.GetRequiredService<IntegrationStore>();
        if (!store.FakeAllowed)
        {
            log.LogWarning("Seed:Demo is ignored in Production: demo data is only available in Development");
            return;
        }
        if ((await store.ListAsync()).Count > 0) return;

        log.LogWarning("Seeding demo integrations with fake data (dry run)");
        (string Id, IntegrationType Type, string Name, int Interval)[] demo =
        [
            ("topdesk", IntegrationType.Topdesk, "TOPdesk (demo)", 15),
            ("push-agent", IntegrationType.PushAgent, "Push agents (demo)", 60),
            ("ad", IntegrationType.ActiveDirectory, "Active Directory (demo)", 240),
            ("intune", IntegrationType.Intune, "Intune (demo)", 60),
            ("crowdstrike", IntegrationType.CrowdStrike, "CrowdStrike Falcon (demo)", 60),
            ("splashtop", IntegrationType.Splashtop, "Splashtop (demo)", 240),
            ("vcenter-1", IntegrationType.VCenter, "vCenter (demo)", 60),
            ("azure", IntegrationType.Azure, "Azure (demo)", 60),
            ("sentinelone", IntegrationType.SentinelOne, "SentinelOne (demo)", 60),
            ("tenable-ot", IntegrationType.TenableOt, "Tenable OT Security (demo)", 240),
            ("lenovo", IntegrationType.Lenovo, "Lenovo warranty (demo)", 60),
        ];
        // Example recipients (example.ch is reserved, never delivered) so the dry run shows planned e-mails.
        await services.GetRequiredService<SettingsStore>().SetAsync(SettingKeys.Notifications, new NotificationConfig
        {
            RecipientGroups = new()
            {
                ["support"] = ["support@example.ch"], ["asset_manager"] = ["assets@example.ch"],
                ["security"] = ["security@example.ch"], ["admins"] = ["it-admins@example.ch"],
            },
            SmtpHost = "smtp.example.ch",
        }, "seed");
        foreach (var (id, type, name, interval) in demo)
        {
            await store.SaveAsync(new IntegrationEntity
            {
                Id = id, Type = type.ToString(), Name = name, Enabled = true, DryRun = true, UseFake = true, IntervalMinutes = interval,
                // So that the devices of the demo have the buttons too. The link is an example, not one Splashtop documents for On-Prem.
                SettingsJson = type == IntegrationType.Splashtop ? """{"deployment":"onprem","gatewayUrl":"https://splashtop.corp.example.ch","sessionLink":"st-business://com.splashtop.business?uuid={uuid}"}""" : "{}",
            }, new Dictionary<string, string>(), "seed");
        }
    }
}
