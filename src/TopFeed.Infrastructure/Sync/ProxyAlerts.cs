using TopFeed.Core.Alerts;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Sources.Proxies;

namespace TopFeed.Infrastructure.Sync;

/// <summary>Alerts for integration proxies: one that waits for an admin, and one that TopFeed does not hear from any more.</summary>
public static class ProxyAlerts
{
    public static readonly TimeSpan SilentAfter = TimeSpan.FromMinutes(30);

    /// <summary>When this TopFeed started: while it was off, no proxy could contact it.</summary>
    public static DateTimeOffset UpSince { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>An approved proxy that has been silent for too long.</summary>
    public static bool IsSilent(IntegrationProxyEntity p, DateTimeOffset now) =>
        p.Status == ProxyStatus.Approved && now - (p.LastContactAt > UpSince ? p.LastContactAt : UpSince) > SilentAfter;

    public static IEnumerable<AlertCandidate> Evaluate(IEnumerable<IntegrationProxyEntity> proxies, IReadOnlyCollection<IntegrationEntity> integrations, DateTimeOffset now)
    {
        foreach (var p in proxies)
        {
            if (p.Status == ProxyStatus.Pending)
                yield return new(AlertType.ProxyApprovalPending, $"proxy_pending:{p.Id}", $"Integration proxy {p.Name} waits for approval",
                    $"{p.Hostname ?? p.Name} registered from {p.RemoteIp ?? "an unknown address"} with the code {ProxyProtocol.Code(p.SecretHash)}. "
                    + "Compare the code with the one the proxy shows, then approve or reject it on the page Integration proxies.");
            else if (IsSilent(p, now))
            {
                var on = integrations.Where(i => i.ProxyId == p.Id && i.Enabled).Select(i => i.Name).Order(StringComparer.CurrentCultureIgnoreCase).ToList();
                yield return new(AlertType.ProxySilent, $"proxy_silent:{p.Id}", $"Integration proxy {p.Name} does not contact TopFeed",
                    $"The last contact was on {p.LastContactAt.UtcDateTime:dd.MM.yyyy HH:mm} UTC. Until it is back, "
                    + (on.Count == 0 ? "nothing comes through it." : $"these integrations are not read: {string.Join(", ", on)}.")
                    + " Check that the proxy runs and reaches TopFeed: its page Status says what is wrong.");
            }
        }
    }
}
