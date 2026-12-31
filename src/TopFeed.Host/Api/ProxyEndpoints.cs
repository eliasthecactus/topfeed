using TopFeed.Host.Security;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Proxies;
using TopFeed.Infrastructure.Sync;
using TopFeed.Sources.Proxies;

namespace TopFeed.Host.Api;

/// <summary>What integration proxies ask (<see cref="ProxyProtocol"/>). TopFeed only answers, it never connects to a proxy.</summary>
public static class ProxyEndpoints
{
    public const string EnrollRateLimit = "proxy-enroll";
    private const long MaxHelloBytes = 16 * 1024, MaxCheckInBytes = 2 * 1024 * 1024, MaxPartBytes = 10 * 1024 * 1024;

    public static void MapProxies(this WebApplication app)
    {
        app.MapPost(ProxyProtocol.Enroll, async (HttpRequest req, IntegrationProxies proxies, CancellationToken ct) =>
        {
            if (WrongVersion(req) is { } wrong) return wrong;
            if (req.Headers[ProxyProtocol.SecretHeader].ToString() is var secret && !ProxyProtocol.LooksLikeSecret(secret)) return Results.Problem("The secret has an unexpected format.", statusCode: 400);
            ProxyHello? hello;
            try { hello = await Endpoints.ReadJsonAsync<ProxyHello>(req.Body, MaxHelloBytes, ct, ProxyProtocol.JsonOptions); }
            catch (Exception ex) when (Endpoints.BodyProblem(ex) is { } problem) { return problem; }
            if (hello is null) return Results.Problem("body is required", statusCode: 400);
            return Answer(new(await proxies.EnrollAsync(secret, hello, AddressOf(req), ct)));
        }).RequireRateLimiting(EnrollRateLimit).DisableAntiforgery().AllowAnonymous().InArea(AccessArea.Proxies);

        app.MapPost(ProxyProtocol.CheckIn, async (HttpRequest req, IntegrationProxies proxies, CancellationToken ct) =>
        {
            if (WrongVersion(req) is { } wrong) return wrong;
            if (await proxies.FindAsync(req.Headers[ProxyProtocol.SecretHeader], ct) is not { } proxy) return Answer(new(ProxyStatus.Unknown));
            ProxyCheckIn? said;
            try { said = await Endpoints.ReadJsonAsync<ProxyCheckIn>(req.Body, MaxCheckInBytes, ct, ProxyProtocol.JsonOptions); }
            catch (Exception ex) when (Endpoints.BodyProblem(ex) is { } problem) { return problem; }
            return said is null ? Results.Problem("body is required", statusCode: 400) : Answer(await proxies.CheckInAsync(proxy.Id, said, AddressOf(req), ct));
        }).DisableAntiforgery().AllowAnonymous().InArea(AccessArea.Proxies);

        app.MapPost(ProxyProtocol.Snapshots, async (HttpRequest req, IntegrationProxies proxies, RequestedSync sync, CancellationToken ct) =>
        {
            var (proxy, refused) = await ApprovedAsync(req, proxies, ct);
            if (proxy is null) return refused!;
            ProxySnapshot? snapshot;
            try { snapshot = await Endpoints.ReadJsonAsync<ProxySnapshot>(req.Body, MaxCheckInBytes, ct, ProxyProtocol.JsonOptions); }
            catch (Exception ex) when (Endpoints.BodyProblem(ex) is { } problem) { return problem; }
            if (snapshot is null) return Results.Problem("body is required", statusCode: 400);
            var (answer, waitedFor) = await proxies.AnnounceAsync(proxy.Id, snapshot, ct);
            if (waitedFor is not null) sync.Start(waitedFor);
            return Results.Json(answer, ProxyProtocol.JsonOptions);
        }).DisableAntiforgery().AllowAnonymous().InArea(AccessArea.Proxies);

        app.MapPut(ProxyProtocol.Snapshots + "/{id:guid}/parts/{number:int}", async (Guid id, int number, HttpRequest req, IntegrationProxies proxies, RequestedSync sync, CancellationToken ct) =>
        {
            var (proxy, refused) = await ApprovedAsync(req, proxies, ct);
            if (proxy is null) return refused!;
            if (req.ContentLength is not (> 0 and <= MaxPartBytes)) return Results.Problem("The size of the part is missing or too large.", statusCode: 413);
            var part = new byte[req.ContentLength.Value];
            try { await req.Body.ReadExactlyAsync(part, ct); }
            catch (Exception ex) when (ex is EndOfStreamException or BadHttpRequestException) { return Results.Problem("the request body could not be read", statusCode: 400); }
            var (answer, waitedFor) = await proxies.TakePartAsync(proxy.Id, id, number, part, ct);
            if (waitedFor is not null) sync.Start(waitedFor);
            return Results.Json(answer, ProxyProtocol.JsonOptions);
        }).DisableAntiforgery().AllowAnonymous().InArea(AccessArea.Proxies);
    }

    private static string? AddressOf(HttpRequest req) => req.HttpContext.Connection.RemoteIpAddress is { } ip ? NetworkAddress.Normalize(ip).ToString() : null;

    private static IResult? WrongVersion(HttpRequest req)
    {
        if (!int.TryParse(req.Headers[ProxyProtocol.VersionHeader], out var version)) return Results.Problem("The version of the protocol is missing.", statusCode: 400);
        return version > ProxyProtocol.Version ? Answer(new(ProxyStatus.UpdateTopFeed)) : version < ProxyProtocol.Oldest ? Answer(new(ProxyStatus.UpdateProxy)) : null;
    }

    private static async Task<(IntegrationProxyEntity? Proxy, IResult? Refused)> ApprovedAsync(HttpRequest req, IntegrationProxies proxies, CancellationToken ct)
    {
        if (WrongVersion(req) is { } wrong) return (null, wrong);
        var proxy = await proxies.FindAsync(req.Headers[ProxyProtocol.SecretHeader], ct);
        return proxy is { Status: ProxyStatus.Approved } ? (proxy, null) : (null, Answer(new(proxy?.Status ?? ProxyStatus.Unknown)));
    }

    private static IResult Answer(ProxyAnswer answer) => Results.Json(answer, ProxyProtocol.JsonOptions, statusCode: answer.Status switch
    {
        ProxyStatus.Approved => 200,
        ProxyStatus.Pending => 202,
        ProxyStatus.Unknown => 401,
        ProxyStatus.Throttled => 429,
        ProxyStatus.UpdateTopFeed or ProxyStatus.UpdateProxy => 426,
        _ => 403,
    });
}

/// <summary>Runs a sync for an integration of a proxy as soon as the delivery somebody asked for ("Sync now") is here.</summary>
public sealed class RequestedSync(SyncOrchestrator orchestrator, IHostApplicationLifetime lifetime, ILogger<RequestedSync> log)
{
    public void Start(string integrationId) => _ = Task.Run(async () =>
    {
        try
        {
            // A sync may be running. After a while the next scheduled one takes the delivery.
            for (var i = 0; i < 20; i++)
            {
                if ((await orchestrator.RunAsync("manual (integration proxy)", integrationId, lifetime.ApplicationStopping)).Status != "skipped") return;
                await Task.Delay(TimeSpan.FromSeconds(15), lifetime.ApplicationStopping);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { log.LogError(ex, "The sync for {Integration} failed", integrationId); }
    });
}
