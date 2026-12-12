using System.Collections.Concurrent;
using System.Text.Json;
using TopFeed.Infrastructure.Sources.Common;

namespace TopFeed.Infrastructure.Sources.CrowdStrike;

/// <summary>Caches Falcon OAuth2 tokens (valid ~30 min) per base URL and client ID.</summary>
public sealed class FalconTokenCache
{
    private readonly ConcurrentDictionary<string, (string Token, DateTimeOffset Expires)> _tokens = new();
    private readonly SemaphoreSlim _lock = new(1, 1);

    private static string Key(Uri baseUri, string clientId, string clientSecret)
    {
        var secretHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(clientSecret)));
        return $"{baseUri}|{clientId}|{secretHash}";
    }

    internal async Task<string> GetAsync(HttpClient http, Uri baseUri, string clientId, string clientSecret, CancellationToken ct)
    {
        var key = Key(baseUri, clientId, clientSecret);
        if (_tokens.TryGetValue(key, out var t) && t.Expires > DateTimeOffset.UtcNow.AddMinutes(1)) return t.Token;
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_tokens.TryGetValue(key, out t) && t.Expires > DateTimeOffset.UtcNow.AddMinutes(1)) return t.Token;
            // 429 is excluded from the resilience handler's retries, so the token request needs the Retry-After aware send too.
            using var res = await HttpSend.WithRetryAfterAsync(http, () => new HttpRequestMessage(HttpMethod.Post, new Uri(baseUri, "oauth2/token"))
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["client_id"] = clientId, ["client_secret"] = clientSecret }),
            }, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                var region = res.Headers.TryGetValues("X-Cs-Region", out var r) ? $" (API client belongs to region '{r.FirstOrDefault()}')" : "";
                throw new SourceApiException($"Falcon token request failed with HTTP {(int)res.StatusCode}{region}.", res.StatusCode);
            }
            var root = await HttpSend.ReadJsonAsync(res, "Falcon token request", ct).ConfigureAwait(false);
            var token = root.Str("access_token") ?? throw new SourceApiException("Falcon token response without access_token.");
            var expires = DateTimeOffset.UtcNow.AddSeconds(root.Long("expires_in") ?? 1799);
            _tokens[key] = (token, expires);
            return token;
        }
        finally { _lock.Release(); }
    }

    internal void Invalidate(Uri baseUri, string clientId, string clientSecret, string rejectedToken)
    {
        var key = Key(baseUri, clientId, clientSecret);
        if (_tokens.TryGetValue(key, out var current) && current.Token == rejectedToken)
            _tokens.TryRemove(new KeyValuePair<string, (string Token, DateTimeOffset Expires)>(key, current));
    }
}
