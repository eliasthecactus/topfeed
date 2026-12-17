using TopFeed.Infrastructure.Notifications;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Security;
using TopFeed.Infrastructure.Sources;
using TopFeed.Infrastructure.Sync;
using TopFeed.Infrastructure.Topdesk;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace TopFeed.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddTopFeedInfrastructure(this IServiceCollection services, string connectionString)
    {
        services.AddDbContextFactory<TopFeedDbContext>(o => o
            .UseNpgsql(connectionString, npg => npg.MigrationsHistoryTable("__ef_migrations"))
            .UseSnakeCaseNamingConvention());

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

        services.AddTopFeedSources();
        services.AddTopFeedTopdesk();
        return services;
    }
}
