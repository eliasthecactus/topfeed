using System.Collections.Concurrent;
using System.Net;
using System.Text;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Topdesk;
using Microsoft.Extensions.Logging;

namespace TopFeed.Topdesk.Tests;

public sealed record RecordedRequest(HttpMethod Method, Uri Uri, string? Authorization, string? Body, string? Accept = null);

/// <summary>Fake HTTP handler: records requests and answers through a callback.</summary>
public sealed class StubHandler(Func<RecordedRequest, HttpResponseMessage> respond) : HttpMessageHandler
{
    public ConcurrentQueue<RecordedRequest> Requests { get; } = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
        var rec = new RecordedRequest(request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(), body, request.Headers.Accept.ToString());
        Requests.Enqueue(rec);
        return respond(rec);
    }

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

public sealed class ListLogger<T> : ILogger<T>
{
    public ConcurrentQueue<string> Messages { get; } = new();
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Messages.Enqueue(formatter(state, exception) + (exception is null ? "" : " " + exception));
}

public static class TestConfig
{
    public const string Password = "s3cr3t-App-Pw!";

    public static IntegrationConfig Topdesk(Dictionary<string, string>? extra = null)
    {
        var settings = new Dictionary<string, string> { ["baseUrl"] = "https://topdesk.example.ch/tas/", ["username"] = "api_topfeed" };
        foreach (var (k, v) in extra ?? []) settings[k] = v;
        return new IntegrationConfig
        {
            Id = "td1", Type = IntegrationType.Topdesk, Name = "TOPdesk", Settings = settings,
            Secrets = new Dictionary<string, string> { ["applicationPassword"] = Password },
        };
    }

    public static (TopdeskClient Client, StubHandler Handler, ListLogger<TopdeskClient> Logger) Client(
        Func<RecordedRequest, HttpResponseMessage> respond, Dictionary<string, string>? settings = null, TopdeskRequestThrottle? throttle = null)
    {
        var handler = new StubHandler(respond);
        var logger = new ListLogger<TopdeskClient>();
        var client = new TopdeskClient(new HttpClient(handler), Topdesk(settings),
            throttle ?? new TopdeskRequestThrottle(1000, 4, delay: (_, _) => Task.CompletedTask), logger);
        return (client, handler, logger);
    }
}
