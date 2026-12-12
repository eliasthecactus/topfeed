using System.Net;

namespace TopFeed.Infrastructure.Sources.Common;

/// <summary>
/// Sends a request and honours 429/503 <c>Retry-After</c> (on top of the standard resilience handler, whose retry budget
/// is short). The request is rebuilt per attempt because <see cref="HttpRequestMessage"/> cannot be sent twice.
/// </summary>
internal static class HttpSend
{
    public static Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = Task.Delay;
    public const int MaxAttempts = 5;
    private static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(2);

    public static async Task<HttpResponseMessage> WithRetryAfterAsync(HttpClient http, Func<HttpRequestMessage> request, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var req = request();
            var response = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.TooManyRequests || attempt >= MaxAttempts) return response;
            var wait = RetryAfter(response) ?? TimeSpan.FromSeconds(Math.Pow(2, attempt));
            response.Dispose();
            await Delay(wait > MaxWait ? MaxWait : wait, ct).ConfigureAwait(false);
        }
    }

    public static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        var ra = response.Headers.RetryAfter;
        if (ra?.Delta is { } delta) return delta;
        if (ra?.Date is { } date) return date - DateTimeOffset.UtcNow is var d && d > TimeSpan.Zero ? d : TimeSpan.Zero;
        return null;
    }

    /// <summary>Throws <see cref="SourceApiException"/> with status and path only (never bodies, which can echo credentials).</summary>
    public static void EnsureSuccess(HttpResponseMessage response, string what)
    {
        if (response.IsSuccessStatusCode) return;
        throw new SourceApiException($"{what} failed with HTTP {(int)response.StatusCode}.", response.StatusCode);
    }
}

public sealed class SourceApiException(string message, HttpStatusCode? status = null) : Exception(message)
{
    public HttpStatusCode? Status { get; } = status;
}
