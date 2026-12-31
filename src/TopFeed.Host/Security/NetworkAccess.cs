using System.Collections.Concurrent;
using System.Net;
using Microsoft.JSInterop;
using TopFeed.Host.Api;
using TopFeed.Infrastructure.Sync;
using IPNetwork = System.Net.IPNetwork;

namespace TopFeed.Host.Security;

/// <summary>Whose address TopFeed sees.</summary>
public enum SenderKind
{
    /// <summary>The client itself, as far as TopFeed can tell.</summary>
    Client,
    /// <summary>The gateway of the container's network: Docker forwarded the connection and hides who sent it.</summary>
    ContainerGateway,
    /// <summary>A proxy that TopFeed does not trust, so what it says about its client is ignored.</summary>
    UntrustedProxy,
    /// <summary>A trusted proxy that does not say who its client is, or not in a way TopFeed can use.</summary>
    SilentProxy,
}

/// <summary>Where a request comes from. Any other kind than a client stands for many people.</summary>
public sealed record Sender(string Address, SenderKind Kind);

/// <summary>A refused address, for the Network access page.</summary>
public sealed record RefusedSender(Sender Sender, AccessArea Area, int Times, DateTimeOffset LastAt);

/// <summary>Metadata of an endpoint: the parts of TopFeed it belongs to. Whoever may open one of them may open it.</summary>
public sealed record AccessAreas(IReadOnlyList<AccessArea> Areas);

/// <summary>
/// Decides by its address who may open which part of TopFeed (<see cref="NetworkAccessConfig"/>), for an installation without
/// a reverse proxy that does it, and also behind one. The address is the one <see cref="ReverseProxyTrust"/> found out. An
/// address that stands for many people only counts when it is in the list itself: Docker's networks lie in 172.16.0.0/12, and
/// with that range allowed everybody would be internal whose connection Docker forwards.
/// </summary>
public sealed class NetworkAccess(SettingsStore settings, IConfiguration configuration, ILogger<NetworkAccess> log)
{
    /// <summary>Way back in for an admin who locked everybody out: false in the configuration switches the rules off.</summary>
    public const string Switch = "NetworkAccess:Enabled";
    private const int MaxRefused = 100;
    private const int MaxLoggedPerHour = 100;
    private static readonly AccessAreas WebOnly = new([AccessArea.Web]);

    private readonly ConcurrentDictionary<HttpContext, Sender> openPages = new();
    private readonly Dictionary<(Sender, AccessArea), (RefusedSender Entry, DateTimeOffset LoggedAt)> refused = [];
    private readonly SemaphoreSlim reloading = new(1, 1);
    private volatile Rules current = new(new NetworkAccessConfig());
    private DateTimeOffset loggingSince = DateTimeOffset.MinValue;
    private int logged;

    /// <summary>The rules with their addresses read.</summary>
    private sealed class Rules(NetworkAccessConfig config)
    {
        private readonly Dictionary<AccessArea, (AccessMode Mode, List<IPNetwork> Networks)> byArea = Enum.GetValues<AccessArea>().ToDictionary(a => a, a =>
        {
            var rule = config.RuleFor(a);
            return (rule.Mode, rule.Addresses.Select(e => NetworkAddress.Read(e, out _)).OfType<IPNetwork>().ToList());
        });

        public bool Enabled => config.Enabled;

        public bool Allow(AccessArea area, Sender sender)
        {
            if (!Enabled) return true;
            var address = IPAddress.TryParse(sender.Address, out var ip) ? ip : null;
            // The health check of the container itself, but not what a proxy next to it passes on.
            if (area == AccessArea.Monitoring && sender.Kind != SenderKind.UntrustedProxy && address is not null && IPAddress.IsLoopback(address)) return true;
            var (mode, networks) = byArea[area];
            return mode switch
            {
                AccessMode.Everyone => true,
                AccessMode.Listed => address is not null && networks.Any(n => sender.Kind == SenderKind.Client ? n.Contains(address)
                    : n.BaseAddress.Equals(address) && n.PrefixLength == address.GetAddressBytes().Length * 8),
                AccessMode.LikeWeb when area != AccessArea.Web => Allow(AccessArea.Web, sender),
                _ => false,
            };
        }
    }

    /// <summary>False: the configuration switches the rules off, whatever the page says.</summary>
    public bool AllowedByConfiguration => configuration.GetValue(Switch, true);

    /// <summary>The rules count now.</summary>
    public bool Active => current.Enabled;

    /// <summary>Addresses refused since the start, the latest first.</summary>
    public IReadOnlyList<RefusedSender> Refused
    {
        get { lock (refused) return refused.Values.Select(r => r.Entry).OrderByDescending(r => r.LastAt).ToList(); }
    }

    /// <summary>
    /// Reads the rules and applies them, also to pages that are open. Rules that cannot be read are an error: taking the
    /// defaults would open what an admin had closed.
    /// </summary>
    public async Task ReloadAsync(CancellationToken ct = default)
    {
        // One at a time, each reading after it got its turn: of two saves shortly after each other the earlier rules must not stay.
        await reloading.WaitAsync(ct);
        try
        {
            var config = AllowedByConfiguration ? await settings.GetOrThrowAsync<NetworkAccessConfig>(SettingKeys.NetworkAccess, ct) : new NetworkAccessConfig();
            current = new Rules(config);
            foreach (var (context, sender) in openPages)
            {
                if (current.Allow(AccessArea.Web, sender)) continue;
                try { context.Abort(); }
                catch (ObjectDisposedException) { } // closed by itself just now
            }
        }
        finally { reloading.Release(); }
    }

    public static Sender SenderOf(HttpContext context) => context.Connection.RemoteIpAddress is { } remote
        ? new Sender(NetworkAddress.Normalize(remote).ToString(), ReverseProxyTrust.KindOf(context)) : new Sender("", SenderKind.Client);

    /// <summary>Whether these rules, saved or not, let the sender open a part.</summary>
    public static bool Allows(NetworkAccessConfig config, AccessArea area, Sender sender) => new Rules(config).Allow(area, sender);

    /// <summary>Why the rules cannot be saved, or null.</summary>
    public static string? Check(NetworkAccessConfig config)
    {
        foreach (var area in Enum.GetValues<AccessArea>())
        {
            var rule = config.RuleFor(area);
            if (rule.Mode != AccessMode.Listed) continue;
            if (rule.Addresses.Select(CheckEntry).FirstOrDefault(p => p is not null) is { } problem) return $"{Title(area)}: {problem}";
            if (config.Enabled && rule.Addresses.Count == 0) return $"{Title(area)}: add at least one address.";
        }
        return null;
    }

    public static string? CheckEntry(string entry) =>
        NetworkAddress.Read(entry, out var problem) is not null ? null : problem + (problem!.EndsWith("every address.", StringComparison.Ordinal) ? " Choose \"Everyone\" instead." : "");

    public static string Title(AccessArea area) => area switch
    {
        AccessArea.Web => "Web interface",
        AccessArea.Card => "Card inside TOPdesk",
        AccessArea.Dashboards => "Dashboards behind a link",
        AccessArea.Reporting => "Excel and Power BI",
        AccessArea.Assistants => "AI assistants",
        AccessArea.Agents => "Push agents",
        AccessArea.Proxies => "Integration proxies",
        _ => "Monitoring",
    };

    /// <summary>The check of every request. Runs after the forwarded headers were applied and before anything answers.</summary>
    public async Task HandleAsync(HttpContext context, RequestDelegate next)
    {
        // Asked about already, as the proxy that passed it on. The agent's own address is one of the other network.
        if (AgentRelay.ProxyOf(context) is not null)
        {
            await next(context);
            return;
        }
        // The endpoint and not the path: there is no second way to spell it. What has no part of its own is the web interface.
        var areas = (context.GetEndpoint()?.Metadata.GetMetadata<AccessAreas>() ?? WebOnly).Areas;
        var sender = SenderOf(context);
        // The connection of an open page lives for hours. It is noted before the check, so that no change of the rules gets past it.
        var page = context.Request.Path.StartsWithSegments("/_blazor");
        if (page) openPages[context] = sender;
        try
        {
            var rules = current;
            if (areas.Any(a => rules.Allow(a, sender))) await next(context);
            else await RefuseAsync(context, sender, areas[0]);
        }
        finally
        {
            if (page) openPages.TryRemove(context, out _);
        }
    }

    /// <summary>Lets the sender of a request open this part, or answers that it may not.</summary>
    public async Task<bool> CheckAsync(HttpContext context, AccessArea area)
    {
        var sender = SenderOf(context);
        if (current.Allow(area, sender)) return true;
        await RefuseAsync(context, sender, area);
        return false;
    }

    private Task RefuseAsync(HttpContext context, Sender sender, AccessArea area)
    {
        Note(sender, area);
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        context.Response.ContentType = "text/plain; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        // Only the client's own address: that of a proxy or of Docker's network is nobody's business.
        return context.Response.WriteAsync($"This part of TopFeed is not open to your address{(sender.Kind == SenderKind.Client && sender.Address.Length > 0 ? $" ({sender.Address})" : "")}. "
                                           + "An administrator of TopFeed decides that on the page Network access.", context.RequestAborted);
    }

    private void Note(Sender sender, AccessArea area)
    {
        var now = DateTimeOffset.UtcNow;
        bool write, last;
        lock (refused)
        {
            var known = refused.TryGetValue((sender, area), out var before);
            // Once an hour for each address: a client that keeps trying must not fill the log.
            write = !known || now - before.LoggedAt > TimeSpan.FromHours(1);
            if (!known && refused.Count >= MaxRefused) refused.Remove(refused.MinBy(r => r.Value.Entry.LastAt).Key);
            refused[(sender, area)] = (new RefusedSender(sender, area, (known ? before.Entry.Times : 0) + 1, now), write ? now : before.LoggedAt);
            // And not more than so many in all: an address that was pushed out of the list by others counts as a new one.
            if (write && now - loggingSince > TimeSpan.FromHours(1)) (loggingSince, logged) = (now, 0);
            write = write && ++logged <= MaxLoggedPerHour;
            last = write && logged == MaxLoggedPerHour;
        }
        if (write) log.LogWarning("Network access: {Address} ({Kind}) was refused for {Area}", sender.Address, sender.Kind, Title(area));
        if (last) log.LogWarning("Network access: {Count} refusals logged within an hour, no more until the hour is over. The page Network access has the latest ones", MaxLoggedPerHour);
    }
}

public static class NetworkAccessExtensions
{
    /// <summary>
    /// Tells a page as which address TopFeed sees the browser now. The page cannot know: its connection stays open when the
    /// computer changes the network or when another proxy is trusted.
    /// </summary>
    public static void MapSender(this IEndpointRouteBuilder app) => app.MapGet("/network-access/sender", (HttpContext context) =>
    {
        context.Response.Headers.CacheControl = "no-store";
        return Results.Text(Json.Write(NetworkAccess.SenderOf(context)), "application/json");
    }).RequireAuthorization(Policies.Viewer);

    /// <summary>The answer of <see cref="MapSender"/> for the browser of this page. Null: the browser does not get through to TopFeed, or the rules refuse it.</summary>
    public static async Task<Sender?> SenderAsync(this IJSRuntime js) => Json.TryRead<Sender>(await js.InvokeAsync<string?>("topFeed.sender"));

    /// <summary>Says to which part of TopFeed an endpoint belongs, for the rules of the Network access page.</summary>
    public static TBuilder InArea<TBuilder>(this TBuilder builder, params AccessArea[] areas) where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new AccessAreas(areas));
}
