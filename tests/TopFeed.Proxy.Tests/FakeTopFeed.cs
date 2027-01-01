using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace TopFeed.Proxy.Tests;

/// <summary>Answers like TopFeed, without one. Each test sets what the answers are.</summary>
internal sealed class FakeTopFeed : HttpMessageHandler
{
    public sealed record Asked(string Method, string Path, IReadOnlyDictionary<string, string> Headers, byte[] Body)
    {
        public T Read<T>() => JsonSerializer.Deserialize<T>(Body, ProxyProtocol.JsonOptions)!;
    }

    private readonly Lock _gate = new();
    private readonly List<Asked> _requests = [];

    public IReadOnlyList<Asked> Requests { get { lock (_gate) return [.. _requests]; } }
    public string Status { get; set; } = ProxyStatus.Approved;
    public bool TakesDns { get; set; }
    public Func<ProxyIntegration, ProxyOrder> Order { get; set; } = i => new(i.Key, false, null, null);
    /// <summary>Takes the place of an answer when it returns one; it can also throw.</summary>
    public Func<Asked, HttpResponseMessage?> Instead { get; set; } = _ => null;

    public int Count(string path) => Requests.Count(r => r.Path.StartsWith(path, StringComparison.Ordinal));
    public ProxyCheckIn LastCheckIn => Requests.Last(r => r.Path == ProxyProtocol.CheckIn).Read<ProxyCheckIn>();
    public ProxySnapshot LastSnapshot => Requests.Last(r => r.Path == ProxyProtocol.Snapshots).Read<ProxySnapshot>();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var headers = request.Headers.Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>()).ToDictionary(h => h.Key, h => string.Join(", ", h.Value), StringComparer.OrdinalIgnoreCase);
        var asked = new Asked(request.Method.Method, request.RequestUri!.PathAndQuery, headers, request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct));
        lock (_gate) _requests.Add(asked);
        if (Instead(asked) is { } instead) return instead;
        return asked.Path switch
        {
            ProxyProtocol.Enroll => Json(HttpStatusCode.Accepted, new ProxyAnswer(ProxyStatus.Pending)),
            ProxyProtocol.CheckIn => Json(Status switch { ProxyStatus.Approved => HttpStatusCode.OK, ProxyStatus.Pending => HttpStatusCode.Accepted, ProxyStatus.Unknown => HttpStatusCode.Unauthorized, _ => HttpStatusCode.Forbidden },
                new ProxyAnswer(Status) { Name = "OT", Integrations = Status == ProxyStatus.Approved ? [.. asked.Read<ProxyCheckIn>().Integrations.Select(Order)] : [], TakesDns = TakesDns }),
            ProxyProtocol.Snapshots => Json(HttpStatusCode.OK, new ProxySnapshotAnswer(ProxySnapshotAnswer.Send, [.. Enumerable.Range(0, asked.Read<ProxySnapshot>().Parts)])),
            _ when asked.Method == "PUT" => Json(HttpStatusCode.OK, new ProxySnapshotAnswer(ProxySnapshotAnswer.Done, [])),
            _ => new(HttpStatusCode.NotFound),
        };
    }

    public static HttpResponseMessage Json<T>(HttpStatusCode status, T body) => new(status) { Content = JsonContent.Create(body, options: ProxyProtocol.JsonOptions) };
}
