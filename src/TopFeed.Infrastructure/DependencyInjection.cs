using TopFeed.Infrastructure.Notifications;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Security;
using TopFeed.Infrastructure.Sources;
using TopFeed.Infrastructure.Sync;
using TopFeed.Infrastructure.Syslog;
using TopFeed.Infrastructure.Topdesk;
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
        services.AddSingleton<AgentSigning>();
        services.AddSingleton<AssetCardKeys>();

        services.AddTopFeedSources();
        services.AddTopFeedTopdesk();
        return services;
    }
}
