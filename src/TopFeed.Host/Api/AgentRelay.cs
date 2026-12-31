using System.Net;
using System.Threading.RateLimiting;
using TopFeed.Host.Security;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Proxies;
using TopFeed.Infrastructure.Sync;
using TopFeed.Sources.Proxies;

namespace TopFeed.Host.Api;

/// <summary>
/// Requests of push agents that an integration proxy passes on (<see cref="ProxyProtocol.Agents"/>). The proxy says who it is,
/// and the request goes on like one the agent sent itself: with the agent's address, and with the agent's own credential.
/// </summary>
public sealed class AgentRelay(IntegrationProxies proxies, NetworkAccess access, IConfiguration configuration) : IDisposable
{
    private static readonly object Proxy = new();

    // In front of the check of the secret, so that nobody can try many. The usual limits of the agents come after it.
    private readonly PartitionedRateLimiter<string> limits = PartitionedRateLimiter.Create<string, string>(address => RateLimitPartition.GetFixedWindowLimiter(address,
        _ => new FixedWindowRateLimiterOptions { PermitLimit = configuration.GetValue("Proxies:AgentRequestsPerAddressPerMinute", 3000), Window = TimeSpan.FromMinutes(1) }));

    /// <summary>The proxy that passed this request on, or null when it came from the agent itself.</summary>
    public static IntegrationProxyEntity? ProxyOf(HttpContext context) => context.Items[Proxy] as IntegrationProxyEntity;

    /// <summary>Has to run before the routing: it changes the path.</summary>
    public async Task HandleAsync(HttpContext context, RequestDelegate next)
    {
        if (!context.Request.Path.StartsWithSegments(ProxyProtocol.Agents, out var path))
        {
            await next(context);
            return;
        }
        if (!await access.CheckAsync(context, AccessArea.Proxies)) return;
        if (!limits.AttemptAcquire(context.Connection.RemoteIpAddress?.ToString() ?? "unknown").IsAcquired)
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            return;
        }
        if (await proxies.FindAsync(context.Request.Headers[ProxyProtocol.SecretHeader], context.RequestAborted) is not { Status: ProxyStatus.Approved } proxy)
        {
            // The agent must not take this for an answer about itself: 401 would make it register again.
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        if (!ProxyProtocol.IsAgentRequest(context.Request.Method, path.Value ?? ""))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        context.Items[Proxy] = proxy;
        context.Request.Path = path;
        if (IPAddress.TryParse(context.Request.Headers[ProxyProtocol.AgentAddressHeader], out var agent)) context.Connection.RemoteIpAddress = agent;
        await next(context);
    }

    public void Dispose() => limits.Dispose();
}
