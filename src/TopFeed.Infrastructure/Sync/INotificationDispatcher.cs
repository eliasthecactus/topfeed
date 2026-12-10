using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Topdesk;

namespace TopFeed.Infrastructure.Sync;

/// <summary>Sends open alerts through the configured channels. Every send goes through the <see cref="ActionDispatcher"/>.</summary>
public interface INotificationDispatcher
{
    /// <returns>Short summary for the run log.</returns>
    Task<string> DispatchAsync(TopFeedDbContext db, ActionDispatcher actions, ITopdeskClient topdesk, NotificationConfig config,
        DateTimeOffset now, CancellationToken ct);
}
