using Microsoft.FluentUI.AspNetCore.Components;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Sources.Proxies;

namespace TopFeed.Host.Components.Shared;

/// <summary>How integration proxies and their integrations are shown.</summary>
public static class ProxyText
{
    public static (string Text, BadgeColor Color, string Tip) Status(IntegrationProxyEntity p, DateTimeOffset now) => p.Status switch
    {
        ProxyStatus.Pending => ("Waits for approval", BadgeColor.Warning, "It registered by itself. Nothing it sends is used until an administrator approves it."),
        ProxyStatus.Approved when now - p.LastContactAt > TimeSpan.FromMinutes(5) => ("No contact", BadgeColor.Danger, "It is approved, but has not contacted TopFeed for more than 5 minutes. It normally does every 30 seconds."),
        ProxyStatus.Approved => ("Connected", BadgeColor.Success, "It is approved and contacts TopFeed regularly."),
        ProxyStatus.Rejected => ("Rejected", BadgeColor.Subtle, "An administrator rejected it. Nothing it sends is used."),
        _ => ("Revoked", BadgeColor.Subtle, "An administrator took the approval back. Nothing it sends is used."),
    };

    /// <summary>What keeps an integration of a proxy from being read, or null when it is read.</summary>
    public static (string Text, BadgeColor Color, string Tip)? Off(IntegrationEntity i, IntegrationProxyEntity? proxy)
    {
        if (i.ProxyId is null) return null;
        if (i.ProxyState == ProxiedState.Removed) return ("Gone in the proxy", BadgeColor.Subtle, "The proxy does not have this integration any more. Its records stay as they are until you delete it here.");
        if (proxy?.Status != ProxyStatus.Approved) return ("Proxy not approved", BadgeColor.Subtle, "The approval of its proxy was taken back, so nothing is read.");
        if (i.ProxyState == ProxiedState.Off) return ("Off in the proxy", BadgeColor.Subtle, "An administrator of the proxy switched it off: the proxy reads and sends nothing. It can only be switched on there.");
        if (i.Paused) return ("Paused", BadgeColor.Warning, "Paused here in TopFeed: the proxy reads and sends nothing.");
        return i.ProxyProblem is { } problem ? ("Not taken", BadgeColor.Danger, problem) : null;
    }

    /// <summary>For example "2 minutes ahead"; null when the clock is right enough.</summary>
    public static string? Clock(IntegrationProxyEntity p) => Math.Abs(p.ClockAheadSeconds) <= TopFeed.Infrastructure.Proxies.IntegrationProxies.ClockTolerance ? null
        : $"{Math.Round(Math.Abs(p.ClockAheadSeconds) / 60.0):0} minutes {(p.ClockAheadSeconds > 0 ? "ahead" : "behind")}";
}
