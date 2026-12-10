using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using TopFeed.Infrastructure.Sources.Common;

namespace TopFeed.Infrastructure.Sources.VCenter;

/// <summary>vSphere Automation REST (<c>/api</c>, 7.0 U2+) session. Dispose deletes the session.</summary>
internal sealed class VCenterRestClient : IAsyncDisposable
{
    private readonly HttpClient _http;
    private readonly Uri _base;
    private readonly string _session;

    private VCenterRestClient(HttpClient http, Uri baseUri, string session) { _http = http; _base = baseUri; _session = session; }

    public static async Task<VCenterRestClient> LoginAsync(HttpClient http, Uri baseUri, string user, string password, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUri, "api/session"));
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}")));
        using var res = await http.SendAsync(req, ct).ConfigureAwait(false);
        HttpSend.EnsureSuccess(res, "vCenter login");
        // The body is the session ID as a JSON string.
        var body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var session = JsonSerializer.Deserialize<string>(body);
        if (string.IsNullOrEmpty(session)) throw new SourceApiException("vCenter login returned no session.");
        return new VCenterRestClient(http, baseUri, session);
    }

    /// <summary>GET returning the parsed JSON, or null for the given tolerated status codes.</summary>
    public async Task<JsonElement?> GetAsync(string path, CancellationToken ct, params HttpStatusCode[] tolerated)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(_base, path));
        req.Headers.Add("vmware-api-session-id", _session);
        using var res = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (tolerated.Contains(res.StatusCode)) return null;
        HttpSend.EnsureSuccess(res, $"vCenter GET {PathOnly(path)}");
        await using var s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(s, cancellationToken: ct).ConfigureAwait(false);
        return doc.RootElement.Clone();
    }

    public async Task<IReadOnlyList<JsonElement>> ListAsync(string path, CancellationToken ct)
    {
        var e = await GetAsync(path, ct).ConfigureAwait(false);
        return e is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray().ToList() : [];
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Delete, new Uri(_base, "api/session"));
            req.Headers.Add("vmware-api-session-id", _session);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var _ = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Session expires on its own; logout failures are irrelevant.
        }
    }

    private static string PathOnly(string path) => path.Split('?')[0];
}
