using System.Collections.Concurrent;
using System.Net;
using System.Threading.RateLimiting;
using TopFeed.Proxy.Link;

namespace TopFeed.Proxy.Agents;

/// <summary>A device whose push agent came through this proxy since its start.</summary>
public sealed record SeenAgent(string Address, DateTimeOffset LastAt, int Requests, int LastAnswer);

/// <summary>
/// Passes on the requests of push agents to TopFeed, and TopFeed's answers back. Only the requests an agent makes
/// (<see cref="ProxyProtocol.IsAgentRequest"/>): nothing else of TopFeed can be reached through a proxy. The answers are signed
/// by TopFeed, so an agent notices when somebody on the way changes them.
/// </summary>
public sealed class AgentForwarder(ProxyConnection connection, TopFeedClient topfeed, ILogger<AgentForwarder> log) : IDisposable
{
    private const int MaxSeen = 5000;
    private static readonly string[] Asked = ["Accept", "User-Agent", "X-Agent-Id", "X-Agent-Secret", "X-Enrollment-Key", "X-API-Key"];
    private static readonly string[] AskedContent = ["Content-Type", "Content-Encoding"];
    private static readonly string[] Answered = ["Retry-After", "X-TopFeed-Key-Id", "X-TopFeed-Signature"];

    private readonly ConcurrentDictionary<string, SeenAgent> seen = new(StringComparer.Ordinal);
    // One device that goes wild must not take the place of the others, and all of them not the memory of the proxy.
    private readonly PartitionedRateLimiter<string> perAddress = PartitionedRateLimiter.Create<string, string>(a =>
        RateLimitPartition.GetFixedWindowLimiter(a, _ => new FixedWindowRateLimiterOptions { PermitLimit = 600, Window = TimeSpan.FromMinutes(1) }));
    private readonly ConcurrencyLimiter together = new(new() { PermitLimit = 32, QueueLimit = 500, QueueProcessingOrder = QueueProcessingOrder.OldestFirst });

    public IReadOnlyList<SeenAgent> Seen => [.. seen.Values.OrderByDescending(s => s.LastAt)];

    public async Task HandleAsync(HttpContext context, RequestDelegate next)
    {
        var path = context.Request.Path.Value ?? "";
        if (!ProxyProtocol.IsAgentRequest(context.Request.Method, path))
        {
            await next(context);
            return;
        }
        var ct = context.RequestAborted;
        if (!connection.Settings.PassesOnAgents)
        {
            // An agent tries again later. Any other answer could make it register again or give up.
            await RefuseAsync(context, 503, "This proxy passes on no push agents. An administrator switches it on under Push agents.");
            return;
        }
        var address = context.Connection.RemoteIpAddress is { } ip ? (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString() : "";
        if (!perAddress.AttemptAcquire(address).IsAcquired)
        {
            await RefuseAsync(context, 429, "Too many requests.");
            return;
        }
        using var lease = await together.AcquireAsync(1, ct);
        if (!lease.IsAcquired)
        {
            await RefuseAsync(context, 503, "Too many agents at the same time. Try again later.");
            return;
        }
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromMinutes(3));
            var request = new HttpRequestMessage { Method = new HttpMethod(context.Request.Method) };
            if (HttpMethods.IsPost(context.Request.Method))
            {
                request.Content = new StreamContent(context.Request.Body);
                foreach (var name in AskedContent)
                    if (context.Request.Headers.TryGetValue(name, out var value)) request.Content.Headers.TryAddWithoutValidation(name, value.ToString());
                if (context.Request.ContentLength is { } length) request.Content.Headers.ContentLength = length;
            }
            foreach (var name in Asked)
                if (context.Request.Headers.TryGetValue(name, out var value)) request.Headers.TryAddWithoutValidation(name, value.ToString());
            if (address.Length > 0) request.Headers.Add(ProxyProtocol.AgentAddressHeader, address);

            using var answer = await topfeed.SendAsync(request, ProxyProtocol.Agents + context.Request.Path.ToUriComponent() + context.Request.QueryString.ToUriComponent(), limit.Token);
            Note(address, (int)answer.StatusCode);
            // A redirect is TopFeed's (or something in front of it) answer to the proxy, not to the agent.
            if ((int)answer.StatusCode is >= 300 and < 400)
            {
                await RefuseAsync(context, 502, "TopFeed cannot be reached.");
                return;
            }
            context.Response.StatusCode = (int)answer.StatusCode;
            context.Response.ContentType = answer.Content.Headers.ContentType?.ToString();
            context.Response.ContentLength = answer.Content.Headers.ContentLength;
            foreach (var name in Answered)
                if (answer.Headers.TryGetValues(name, out var values)) context.Response.Headers[name] = values.ToArray();
            await answer.Content.CopyToAsync(context.Response.Body, limit.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is TopFeedException or HttpRequestException or IOException or OperationCanceledException)
        {
            log.LogWarning("A request of the push agent at {Address} could not be passed on: {Reason}", address, TopFeedClient.Reason(ex));
            Note(address, 502);
            if (context.Response.HasStarted) context.Abort();
            else await RefuseAsync(context, 502, "TopFeed cannot be reached.");
        }
    }

    private void Note(string address, int answer)
    {
        if (seen.Count >= MaxSeen && !seen.ContainsKey(address) && seen.Values.MinBy(s => s.LastAt) is { } oldest) seen.TryRemove(oldest.Address, out _);
        seen.AddOrUpdate(address, a => new(a, DateTimeOffset.UtcNow, 1, answer), (_, s) => s with { LastAt = DateTimeOffset.UtcNow, Requests = s.Requests + 1, LastAnswer = answer });
    }

    private static Task RefuseAsync(HttpContext context, int status, string message)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new { status = "proxy", message }, context.RequestAborted);
    }

    public void Dispose()
    {
        perAddress.Dispose();
        together.Dispose();
    }
}
