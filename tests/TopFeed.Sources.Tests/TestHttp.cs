using System.Net;
using System.Text;

namespace TopFeed.Sources.Tests;

/// <summary>Routes requests by "METHOD path?query" prefix to canned responses and records what was sent.</summary>
internal sealed class FakeHandler : HttpMessageHandler
{
    private readonly List<(string Method, string PathPrefix, Func<HttpRequestMessage, HttpResponseMessage> Respond)> _routes = [];
    public List<HttpRequestMessage> Requests { get; } = [];
    public List<string> Bodies { get; } = [];

    public FakeHandler On(string method, string pathPrefix, Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        _routes.Add((method, pathPrefix, respond));
        return this;
    }

    public FakeHandler Json(string method, string pathPrefix, string json, HttpStatusCode status = HttpStatusCode.OK) =>
        On(method, pathPrefix, _ => new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") });

    public FakeHandler Status(string method, string pathPrefix, HttpStatusCode status) =>
        On(method, pathPrefix, _ => new HttpResponseMessage(status) { Content = new StringContent("{}") });

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Requests.Add(request);
        Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct));
        var target = Uri.UnescapeDataString(request.RequestUri!.PathAndQuery);
        // Longest matching prefix wins, so "/api/vcenter/vm/vm-1/guest" beats "/api/vcenter/vm/vm-1".
        // Equal prefixes: the route registered last wins (lets a test override a default route).
        var route = _routes.Select((r, i) => (r, i))
            .Where(x => x.r.Method == request.Method.Method && target.StartsWith(x.r.PathPrefix, StringComparison.Ordinal))
            .OrderByDescending(x => x.r.PathPrefix.Length).ThenByDescending(x => x.i).Select(x => x.r).FirstOrDefault();
        return route.Respond is null ? new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") } : route.Respond(request);
    }
}

internal sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
}
