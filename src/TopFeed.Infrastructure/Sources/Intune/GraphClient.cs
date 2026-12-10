using System.Net.Http.Headers;
using System.Text.Json;
using TopFeed.Infrastructure.Sources.Common;
using Azure.Core;

namespace TopFeed.Infrastructure.Sources.Intune;

/// <summary>Graph v1.0 GET/POST with bearer token from Azure.Identity and 429 Retry-After handling.</summary>
internal sealed class GraphClient(HttpClient http, TokenCredential credential)
{
    public static readonly Uri BaseUri = new("https://graph.microsoft.com/v1.0/");
    private static readonly string[] Scopes = ["https://graph.microsoft.com/.default"];
    private AccessToken _token;

    public async Task<JsonElement> GetAsync(Uri uri, CancellationToken ct) => await SendJsonAsync(HttpMethod.Get, uri, null, ct).ConfigureAwait(false);

    public async Task<JsonElement> PostAsync(Uri uri, object body, CancellationToken ct) => await SendJsonAsync(HttpMethod.Post, uri, body, ct).ConfigureAwait(false);

    private async Task<JsonElement> SendJsonAsync(HttpMethod method, Uri uri, object? body, CancellationToken ct)
    {
        var token = await TokenAsync(ct).ConfigureAwait(false);
        using var res = await HttpSend.WithRetryAfterAsync(http, () =>
        {
            var req = new HttpRequestMessage(method, uri);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (body is not null) req.Content = JsonContent(body);
            return req;
        }, ct).ConfigureAwait(false);
        HttpSend.EnsureSuccess(res, $"Graph {method} {uri.AbsolutePath}");
        await using var s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(s, cancellationToken: ct).ConfigureAwait(false);
        return doc.RootElement.Clone();
    }

    /// <summary>Downloads a pre-signed URL (report export). No Authorization header: the URL carries its own SAS.</summary>
    public async Task<Stream> DownloadAsync(Uri uri, CancellationToken ct)
    {
        var res = await HttpSend.WithRetryAfterAsync(http, () => new HttpRequestMessage(HttpMethod.Get, uri), ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            var code = (int)res.StatusCode;
            res.Dispose();
            throw new SourceApiException($"Report download failed with HTTP {code}.");
        }
        var ms = new MemoryStream();
        await (await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false)).CopyToAsync(ms, ct).ConfigureAwait(false);
        res.Dispose();
        ms.Position = 0;
        return ms;
    }

    private async Task<string> TokenAsync(CancellationToken ct)
    {
        if (_token.Token is null || _token.ExpiresOn < DateTimeOffset.UtcNow.AddMinutes(2))
        {
            _token = await credential.GetTokenAsync(new TokenRequestContext(Scopes), ct).ConfigureAwait(false);
        }
        return _token.Token;
    }

    private static StringContent JsonContent(object body) =>
        new(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, new MediaTypeHeaderValue("application/json"));
}
