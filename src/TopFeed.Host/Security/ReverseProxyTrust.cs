using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using IPNetwork = System.Net.IPNetwork;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;
using TopFeed.Infrastructure.Sync;

namespace TopFeed.Host.Security;

/// <summary>Where a trusted proxy address comes from.</summary>
public sealed record TrustedProxy(string Address, string Origin);

/// <summary>
/// Applies X-Forwarded-For, -Proto and -Host from trusted reverse proxies only. What is trusted comes from the
/// configuration (<c>ForwardedHeaders:*</c>, read at start) and from the Certificates page (<see cref="ReverseProxyConfig"/>),
/// which takes effect at once. Nobody trusted: the headers are ignored. ASP.NET Core would trust every sender with empty
/// lists, and then any client could fake its address and get around the rate limits and the sign-in lockout.
/// </summary>
public sealed class ReverseProxyTrust(IConfiguration configuration, SettingsStore settings, ILoggerFactory loggers)
{
    private static readonly TimeSpan RefreshAfter = TimeSpan.FromMinutes(2);
    private readonly ILogger log = loggers.CreateLogger<ReverseProxyTrust>();
    private volatile State current = new(null, []);
    private DateTimeOffset loadedAt = DateTimeOffset.MinValue;
    private int refreshing;

    private sealed record State(ForwardedHeadersMiddleware? Middleware, IReadOnlyList<TrustedProxy> Trusted);

    /// <summary>What is trusted now, with its origin.</summary>
    public IReadOnlyList<TrustedProxy> Trusted => current.Trusted;

    /// <summary>Forwarded headers are read (something is trusted).</summary>
    public bool Active => current.Middleware is not null;

    /// <summary>The proxies the configuration trusts (environment variables, appsettings): read-only on the page.</summary>
    public IReadOnlyList<TrustedProxy> FromConfiguration()
    {
        var section = configuration.GetSection("ForwardedHeaders");
        if (!section.GetValue("Enabled", false)) return [];
        var proxies = (section.GetSection("KnownProxies").Get<string[]>() ?? []).Concat(section.GetSection("KnownNetworks").Get<string[]>() ?? []);
        return proxies.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => new TrustedProxy(p.Trim(), "configuration")).ToList();
    }

    /// <summary>
    /// The networks of this container's own interfaces (IPv4 and IPv6, no loopback or link-local); empty outside a
    /// container. A proxy on the Docker host reaches a published port from the gateway of such a network.
    /// </summary>
    public static IReadOnlyList<string> ContainerNetworks()
    {
        if (!InContainer()) return [];
        var result = new List<string>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback || nic.OperationalStatus != OperationalStatus.Up) continue;
                foreach (var u in nic.GetIPProperties().UnicastAddresses)
                {
                    if (u.Address.IsIPv6LinkLocal || IPAddress.IsLoopback(u.Address)) continue;
                    if (u.Address.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)) continue;
                    var net = new IPNetwork(Mask(u.Address, u.PrefixLength), u.PrefixLength);
                    if (!result.Contains(net.ToString())) result.Add(net.ToString());
                }
            }
        }
        catch (NetworkInformationException) { }
        return result;
    }

    private static bool InContainer() =>
        string.Equals(Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER"), "true", StringComparison.OrdinalIgnoreCase) || File.Exists("/.dockerenv");

    private static IPAddress Mask(IPAddress address, int prefix)
    {
        var bytes = address.GetAddressBytes();
        for (var i = 0; i < bytes.Length; i++)
        {
            var bits = Math.Clamp(prefix - i * 8, 0, 8);
            bytes[i] &= (byte)(0xFF << (8 - bits));
        }
        return new IPAddress(bytes);
    }

    /// <summary>
    /// Checks one entry of the page: an IP address or a network in CIDR notation, never one that covers every address.
    /// Null when it is valid, otherwise the reason.
    /// </summary>
    public static string? Check(string entry)
    {
        var e = entry.Trim();
        if (IPAddress.TryParse(e, out var ip))
            return ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) ? $"'{e}' is not the address of a proxy." : null;
        if (!IPNetwork.TryParse(e, out var net)) return $"'{e}' is neither an IP address nor a network like 172.30.50.0/24.";
        return net.PrefixLength < 8 ? $"'{e}' covers too many addresses: any client in it could fake its address." : null;
    }

    /// <summary>Reads the page's setting again and applies it, together with the configuration.</summary>
    public async Task ReloadAsync(CancellationToken ct = default)
    {
        var page = await settings.GetAsync<ReverseProxyConfig>(SettingKeys.ReverseProxy, ct);
        var trusted = FromConfiguration().ToList();
        if (page.Enabled)
        {
            trusted.AddRange(page.Trusted.Where(t => !string.IsNullOrWhiteSpace(t) && Check(t) is null).Select(t => new TrustedProxy(t.Trim(), "Certificates page")));
            if (page.TrustContainerNetworks) trusted.AddRange(ContainerNetworks().Select(n => new TrustedProxy(n, "container network")));
        }
        trusted = trusted.DistinctBy(t => t.Address).ToList();

        ForwardedHeadersMiddleware? middleware = null;
        if (trusted.Count > 0)
        {
            var options = new ForwardedHeadersOptions
            {
                ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost,
            };
            options.KnownIPNetworks.Clear();
            options.KnownProxies.Clear();
            foreach (var t in trusted)
            {
                if (IPAddress.TryParse(t.Address, out var ip)) options.KnownProxies.Add(ip);
                else if (IPNetwork.TryParse(t.Address, out var net)) options.KnownIPNetworks.Add(net);
                else log.LogWarning("Trusted proxy '{Address}' ({Origin}) is neither an IP address nor a network; it is ignored.", t.Address, t.Origin);
            }
            middleware = new ForwardedHeadersMiddleware(_ => Task.CompletedTask, loggers, Options.Create(options));
        }
        current = new State(middleware, trusted);
        loadedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Applies the forwarded headers of a request from a trusted proxy. Reloads the setting now and then, so a change on
    /// another instance arrives here too.
    /// </summary>
    public void Apply(HttpContext context)
    {
        current.Middleware?.ApplyForwarders(context);
        if (DateTimeOffset.UtcNow - loadedAt > RefreshAfter && Interlocked.Exchange(ref refreshing, 1) == 0)
            _ = Task.Run(async () =>
            {
                try { await ReloadAsync(); }
                catch (Exception ex) { log.LogWarning(ex, "The reverse proxy setting could not be read again."); }
                finally { Volatile.Write(ref refreshing, 0); }
            });
    }
}
