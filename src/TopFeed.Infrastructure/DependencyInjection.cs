using TopFeed.Infrastructure.Notifications;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Sources.Security;
using TopFeed.Sources;
using TopFeed.Infrastructure.Sync;
using TopFeed.Infrastructure.Syslog;
using TopFeed.Infrastructure.Topdesk;
using TopFeed.Infrastructure.Warranties;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace TopFeed.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddTopFeedInfrastructure(this IServiceCollection services, string connectionString)
    {
        // Audit entries and alerts go to syslog from wherever they are saved (Syslog page).
        services.AddSingleton<SyslogQueue>();
        services.AddSingleton<SyslogAuditInterceptor>();
        services.AddSingleton<SyslogForwarder>();
        services.AddDbContextFactory<TopFeedDbContext>((sp, o) => o
            .UseNpgsql(connectionString, npg => npg.MigrationsHistoryTable("__ef_migrations"))
            .UseSnakeCaseNamingConvention()
            .AddInterceptors(sp.GetRequiredService<SyslogAuditInterceptor>()));

        services.AddSingleton<SecretProtector>();
        services.AddSingleton<IStateStore, DbStateStore>();
        services.AddSingleton<TrustedCaStore>();
        services.AddSingleton<SettingsStore>();
        services.AddSingleton<IntegrationStore>();
        services.AddSingleton<NotificationRenderer>();
        services.AddSingleton<TopdeskIncidentNotifier>();
        services.AddSingleton<INotificationDispatcher, NotificationDispatcher>();
        services.AddSingleton<SyncOrchestrator>();
        services.AddSingleton<ResetService>();
        services.AddSingleton<MatchResolutionService>();
        services.AddSingleton<AdminActionsService>();
        services.AddSingleton<AgentEnrollmentService>();
        services.AddSingleton<Proxies.IntegrationProxies>();
        services.AddSingleton<AgentSigning>();
        services.AddSingleton<AssetCardKeys>();

        services.AddTopFeedSources();
        services.AddSingleton<LenovoClient>();
        services.AddSingleton<WarrantyLookup>();
        services.AddTopFeedTopdesk();
        return services;
    }
}
