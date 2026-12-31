using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace TopFeed.Proxy.Link;

/// <summary>TopFeed did not answer, or not in a way the proxy understands. The message is for people.</summary>
public sealed class TopFeedException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The certificate a server presented, for an admin to compare.</summary>
/// <param name="Trusted">An authority this proxy trusts vouches for it.</param>
public sealed record SeenCertificate(bool Trusted, string Subject, DateTimeOffset NotAfter, string Sha256, string Key);

/// <summary>Makes the connections to TopFeed. A class of its own so that tests can put TopFeed itself in its place.</summary>
public class TopFeedConnections(TrustedCaStore authorities)
{
    /// <param name="trustedKey">A server with this key is TopFeed, whatever its certificate says.</param>
    /// <param name="seen">Gets the certificate, and every certificate is accepted: only to show it, never with the secret.</param>
    public virtual HttpMessageHandler Create(string? httpProxy, string? trustedKey, Action<SeenCertificate>? seen = null)
    {
        var handler = authorities.CreateHandler();
        handler.ConnectTimeout = TimeSpan.FromSeconds(20);
        handler.UseProxy = httpProxy is not null;
        if (httpProxy is not null) handler.Proxy = new WebProxy(httpProxy);
        handler.SslOptions = new SslClientAuthenticationOptions
        {
            RemoteCertificateValidationCallback = (sender, certificate, chain, errors) =>
            {
                var trusted = authorities.Validate(sender, certificate, chain, errors);
                if (certificate is null) return false;
                if (trusted && seen is null) return true;
                var c = certificate as X509Certificate2 ?? X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
                var key = ServerCertificateService.KeySha256(c);
                seen?.Invoke(new(trusted, c.Subject, c.NotAfter, ServerCertificateService.Sha256(c), key));
                return seen is not null || key == trustedKey;
            },
        };
        return handler;
    }
}

/// <summary>What the proxy asks TopFeed (<see cref="ProxyProtocol"/>).</summary>
public sealed class TopFeedClient : IDisposable
{
    private readonly ProxyConnection connection;
    private readonly TopFeedConnections connections;
    private readonly Lock gate = new();
    private (string? HttpProxy, string? TrustedKey) made;
    private HttpClient? http;

    public TopFeedClient(ProxyConnection connection, TopFeedConnections connections)
    {
        this.connection = connection;
        this.connections = connections;
    }

    private HttpClient Http()
    {
        var s = connection.Settings;
        lock (gate)
        {
            if (http is not null && made == (s.HttpProxy, s.TrustedKey)) return http;
            // The old one is not disposed: requests may still run on it, and its connections close by themselves.
            made = (s.HttpProxy, s.TrustedKey);
            return http = new HttpClient(connections.Create(s.HttpProxy, s.TrustedKey)) { Timeout = Timeout.InfiniteTimeSpan };
        }
    }

    /// <summary>The certificate of a server. Nothing about this proxy is sent.</summary>
    public async Task<SeenCertificate?> LookAsync(string url, string? httpProxy, CancellationToken ct = default)
    {
        SeenCertificate? seen = null;
        using var client = new HttpClient(connections.Create(string.IsNullOrWhiteSpace(httpProxy) ? null : httpProxy.Trim(), null, c => seen = c)) { Timeout = TimeSpan.FromSeconds(30) };
        try { using var answer = await client.GetAsync(new Uri(new Uri(url.Trim()), "/health/live"), HttpCompletionOption.ResponseHeadersRead, ct); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            if (seen is null) throw new TopFeedException(Reason(ex), ex);
        }
        return seen;
    }

    public Task<ProxyAnswer> EnrollAsync(ProxyHello hello, CancellationToken ct) => AskAsync(ProxyProtocol.Enroll, hello, ct);
    public Task<ProxyAnswer> CheckInAsync(ProxyCheckIn said, CancellationToken ct) => AskAsync(ProxyProtocol.CheckIn, said, ct);

    private async Task<ProxyAnswer> AskAsync<T>(string path, T body, CancellationToken ct)
    {
        return await WithinAsync(TimeSpan.FromSeconds(100), ct, async limit =>
        {
            using var answer = await SendAsync(new HttpRequestMessage { Method = HttpMethod.Post, Content = JsonContent.Create(body, options: ProxyProtocol.JsonOptions) }, path, limit);
            // These have an answer of the protocol in them.
            if (answer.StatusCode is HttpStatusCode.OK or HttpStatusCode.Accepted or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests or HttpStatusCode.UpgradeRequired
                && await ReadAsync<ProxyAnswer>(answer, limit) is { Status: { Length: > 0 } } said) return said;
            throw await UnexpectedAsync(answer, limit);
        });
    }

    public Task<ProxySnapshotAnswer> AnnounceAsync(ProxySnapshot snapshot, CancellationToken ct) =>
        DeliverAsync(new HttpRequestMessage { Method = HttpMethod.Post, Content = JsonContent.Create(snapshot, options: ProxyProtocol.JsonOptions) }, ProxyProtocol.Snapshots, ct);

    public Task<ProxySnapshotAnswer> SendPartAsync(Guid snapshot, int number, byte[] part, CancellationToken ct) =>
        DeliverAsync(new HttpRequestMessage { Method = HttpMethod.Put, Content = new ByteArrayContent(part) }, $"{ProxyProtocol.Snapshots}/{snapshot}/parts/{number}", ct);

    private Task<ProxySnapshotAnswer> DeliverAsync(HttpRequestMessage request, string path, CancellationToken ct) => WithinAsync(TimeSpan.FromMinutes(5), ct, async limit =>
    {
        using var answer = await SendAsync(request, path, limit);
        return answer.StatusCode == HttpStatusCode.OK && await ReadAsync<ProxySnapshotAnswer>(answer, limit) is { Status: { Length: > 0 } } said ? said : throw await UnexpectedAsync(answer, limit);
    });

    /// <summary>Runs a request and the reading of its answer: a server that stops in the middle must not hold up the proxy.</summary>
    private static async Task<T> WithinAsync<T>(TimeSpan time, CancellationToken ct, Func<CancellationToken, Task<T>> ask)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(time);
        try { return await ask(limit.Token); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException && !ct.IsCancellationRequested) { throw new TopFeedException(Reason(ex), ex); }
    }

    /// <summary>Sends a request with the secret of this proxy.</summary>
    /// <param name="pathAndQuery">Begins with a slash: the request goes to the TopFeed that is set up and nowhere else.</param>
    /// <exception cref="TopFeedException">No TopFeed is set up.</exception>
    public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, string pathAndQuery, CancellationToken ct)
    {
        using (request)
        {
            if (connection is not { Settings.Url: { } url, Secret: { } secret }) throw new TopFeedException("No TopFeed is set up yet.");
            request.RequestUri = new Uri(url + pathAndQuery);
            request.Headers.Add(ProxyProtocol.SecretHeader, secret);
            request.Headers.Add(ProxyProtocol.VersionHeader, ProxyProtocol.Version.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return await Http().SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
    }

    private static async Task<T?> ReadAsync<T>(HttpResponseMessage answer, CancellationToken ct) where T : class
    {
        if (answer.Content.Headers.ContentType?.MediaType != "application/json") return null;
        try { return await answer.Content.ReadFromJsonAsync<T>(ProxyProtocol.JsonOptions, ct); }
        catch (JsonException) { return null; }
    }

    private static async Task<TopFeedException> UnexpectedAsync(HttpResponseMessage answer, CancellationToken ct)
    {
        var code = (int)answer.StatusCode;
        if (answer.StatusCode == HttpStatusCode.Forbidden && answer.Content.Headers.ContentType?.MediaType == "text/plain")
        {
            // The rules by address of TopFeed, or something in front of it.
            var text = await answer.Content.ReadAsStringAsync(ct);
            return new(text.Length <= 400 ? text : "TopFeed refuses this proxy (403).");
        }
        return new(code switch
        {
            >= 300 and < 400 => $"The server answers with a redirect to {answer.Headers.Location}. Enter the address TopFeed itself has.",
            404 or 405 => "The server answers, but it is no TopFeed that knows integration proxies. Check the address, and update TopFeed if it is older than this proxy.",
            413 => "The server refuses the size of a delivery (413). A reverse proxy in front of TopFeed has to allow requests of 10 MB.",
            429 => "TopFeed gets too many requests from this address (429). The proxy tries again.",
            >= 500 => $"TopFeed or a reverse proxy in front of it reports an error ({code}). The proxy tries again.",
            _ => $"TopFeed answers in an unexpected way ({code}).",
        });
    }

    /// <summary>Why a request failed, for people.</summary>
    public static string Reason(Exception ex) => ex switch
    {
        HttpRequestException { InnerException: AuthenticationException } => "The certificate of the server is not trusted. Check it on the page Connection, or upload the certificate authority on the page Certificates.",
        HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } => "The name of the server is not known here. Check the address and the DNS of this network.",
        HttpRequestException { HttpRequestError: HttpRequestError.ProxyTunnelError } => $"The HTTP proxy refuses the connection: {ex.Message}",
        HttpRequestException => $"The server cannot be reached: {ex.InnerException?.Message ?? ex.Message}",
        OperationCanceledException => "The server does not answer in time.",
        IOException => $"The connection was cut: {ex.Message}",
        _ => ex.Message,
    };

    public void Dispose() => http?.Dispose();
}
