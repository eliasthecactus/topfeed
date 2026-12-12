using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using TopFeed.Infrastructure.Sources.Common;

namespace TopFeed.Infrastructure.Sources.CrowdStrike;

/// <summary>Authenticated Falcon API calls; refreshes the token once on 401, honours 429 Retry-After.</summary>
internal sealed class FalconClient(HttpClient http, FalconTokenCache tokens, Uri baseUri, string clientId, string clientSecret)
{
    public Uri BaseUri => baseUri;

    public Task<JsonElement> GetAsync(string pathAndQuery, CancellationToken ct) => SendAsync(HttpMethod.Get, pathAndQuery, null, ct);

    public Task<JsonElement> PostAsync(string path, object body, CancellationToken ct) => SendAsync(HttpMethod.Post, path, JsonSerializer.Serialize(body), ct);

    private async Task<JsonElement> SendAsync(HttpMethod method, string pathAndQuery, string? body, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await tokens.GetAsync(http, baseUri, clientId, clientSecret, ct).ConfigureAwait(false);
            using var res = await HttpSend.WithRetryAfterAsync(http, () =>
            {
                var req = new HttpRequestMessage(method, new Uri(baseUri, pathAndQuery));
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                if (body is not null) req.Content = new StringContent(body, Encoding.UTF8, "application/json");
                return req;
            }, ct).ConfigureAwait(false);
            if (res.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                tokens.Invalidate(baseUri, clientId, clientSecret, token);
                continue;
            }
            HttpSend.EnsureSuccess(res, $"Falcon {method} {pathAndQuery.Split('?')[0]}");
            await using var s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(s, cancellationToken: ct).ConfigureAwait(false);
            return doc.RootElement.Clone();
        }
    }
}
