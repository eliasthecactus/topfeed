using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using Microsoft.EntityFrameworkCore;

namespace TopFeed.Host.Startup;

/// <summary>Applies migrations and, in demo mode, seeds fake integrations (all in dry run).</summary>
public static class DatabaseInitializer
{
    public static async Task InitializeAsync(IServiceProvider services, IConfiguration config, ILogger log)
    {
        var factory = services.GetRequiredService<IDbContextFactory<TopFeedDbContext>>();
        await using (var db = await factory.CreateDbContextAsync())
        {
            await db.Database.MigrateAsync();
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
                Id = id, Type = type.ToString(), Name = name, Enabled = true, DryRun = true, UseFake = true, IntervalMinutes = interval, SettingsJson = "{}",
            }, new Dictionary<string, string>(), "seed");
        }
    }
}
