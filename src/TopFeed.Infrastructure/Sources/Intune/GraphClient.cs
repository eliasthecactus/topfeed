using System.Net.Http.Headers;
using System.Text.Json;
using TopFeed.Infrastructure.Sources.Common;
using Azure.Core;

namespace TopFeed.Infrastructure.Sources.Intune;

/// <summary>
/// Graph v1.0 GET/POST with bearer token from Azure.Identity and 429 Retry-After handling. With another
/// <paramref name="scope"/> also for Azure Resource Manager; <paramref name="api"/> names it in error messages.
/// </summary>
internal sealed class GraphClient(HttpClient http, TokenCredential credential, string scope = GraphClient.GraphScope, string api = "Graph")
{
    public static readonly Uri BaseUri = new("https://graph.microsoft.com/v1.0/");
    private const string GraphScope = "https://graph.microsoft.com/.default";
    /// <summary>In a reference, so that requests running at the same time never see a half-written token.</summary>
    private volatile TokenBox? _token;
    private sealed record TokenBox(AccessToken Value);

    public async Task<JsonElement> GetAsync(Uri uri, CancellationToken ct) => await SendJsonAsync(HttpMethod.Get, uri, null, ct).ConfigureAwait(false);

    public async Task<JsonElement> PostAsync(Uri uri, object body, CancellationToken ct) => await SendJsonAsync(HttpMethod.Post, uri, body, ct).ConfigureAwait(false);

    private async Task<JsonElement> SendJsonAsync(HttpMethod method, Uri uri, object? body, CancellationToken ct)
    {
        var what = $"{api} {method} {uri.AbsolutePath}";
        string? claims = null;
        for (var attempt = 0; ; attempt++)
        {
            var token = await TokenAsync(claims, ct).ConfigureAwait(false);
            using var res = await HttpSend.WithRetryAfterAsync(http, () =>
            {
                var req = new HttpRequestMessage(method, uri);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                if (body is not null) req.Content = JsonContent(body);
                return req;
            }, ct).ConfigureAwait(false);
            if (res.StatusCode == System.Net.HttpStatusCode.Unauthorized && attempt == 0)
            {
                // The token was revoked or expired early (or Graph asks for fresh claims): get a new one and try once more.
                claims = ClaimsChallenge(res);
                _token = null;
                continue;
            }
            HttpSend.EnsureSuccess(res, what);
            return await HttpSend.ReadJsonAsync(res, what, ct).ConfigureAwait(false);
        }
    }

    /// <summary>The claims of a <c>WWW-Authenticate: Bearer ... claims="base64"</c> challenge (continuous access evaluation), or null.</summary>
    internal static string? ClaimsChallenge(HttpResponseMessage res)
    {
        foreach (var header in res.Headers.WwwAuthenticate)
        {
            if (!string.Equals(header.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase) || header.Parameter is null) continue;
            var m = System.Text.RegularExpressions.Regex.Match(header.Parameter, "(?:^|[,\\s])claims=\"(?<c>[A-Za-z0-9+/_=-]+)\"");
            if (!m.Success) continue;
            try
            {
                var b64 = m.Groups["c"].Value.Replace('-', '+').Replace('_', '/');
                b64 = b64.PadRight(b64.Length + (4 - b64.Length % 4) % 4, '=');
                return System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(b64));
            }
            catch (FormatException) { }
        }
        return null;
    }

    private const long MaxDownloadBytes = 512L * 1024 * 1024;

    /// <summary>Downloads a pre-signed URL (report export). No Authorization header: the URL carries its own SAS.</summary>
    public async Task<Stream> DownloadAsync(Uri uri, CancellationToken ct)
    {
        if (uri.Scheme != Uri.UriSchemeHttps)
            throw new SourceApiException("Report download URL must use https.");
        using var res = await HttpSend.WithRetryAfterAsync(http, () => new HttpRequestMessage(HttpMethod.Get, uri), ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
            throw new SourceApiException($"Report download failed with HTTP {(int)res.StatusCode}.", res.StatusCode);
        var tempPath = Path.Combine(Path.GetTempPath(), $"topfeed-report-{Guid.NewGuid():N}.zip");
        var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        try
        {
            await using var src = await HttpSend.BodyAsync(res, "Report download", ct, total: HttpSend.DownloadTotalTimeout).ConfigureAwait(false);
            var buffer = new byte[81920];
            long total = 0;
            int n;
            while ((n = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                if ((total += n) > MaxDownloadBytes) throw new SourceApiException("Report download exceeded size limit.");
                await fs.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            }
            fs.Position = 0;
            return fs;
        }
        catch
        {
            await fs.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task<string> TokenAsync(string? claims, CancellationToken ct)
    {
        var token = _token;
        if (claims is not null || token is null || token.Value.ExpiresOn < DateTimeOffset.UtcNow.AddMinutes(2))
        {
            // With claims Azure.Identity skips its token cache, which is what makes the retry after a 401 use a new token.
            _token = token = new TokenBox(await credential.GetTokenAsync(new TokenRequestContext([scope], claims: claims), ct).ConfigureAwait(false));
        }
        return token.Value.Token;
    }

    private static StringContent JsonContent(object body) =>
        new(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, new MediaTypeHeaderValue("application/json"));
}
