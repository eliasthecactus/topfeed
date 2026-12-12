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

    /// <summary>
    /// Longest wait for the next bytes of a response body. The resilience handler's timeouts end when the response
    /// headers arrive, so without this a connection that stalls in the middle of a body would hang the sync for ever.
    /// </summary>
    public static readonly TimeSpan BodyIdleTimeout = TimeSpan.FromSeconds(60);
    /// <summary>Longest time for reading one API response body in total.</summary>
    public static readonly TimeSpan BodyTotalTimeout = TimeSpan.FromMinutes(5);
    /// <summary>Longest time for a file download (Intune report ZIP) in total.</summary>
    public static readonly TimeSpan DownloadTotalTimeout = TimeSpan.FromMinutes(30);

    /// <summary>The response body as a stream whose reads time out (idle and in total) with a <see cref="SourceApiException"/>.</summary>
    public static async Task<Stream> BodyAsync(HttpResponseMessage response, string what, CancellationToken ct, TimeSpan? idle = null, TimeSpan? total = null)
    {
        var inner = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return new TimeoutReadStream(inner, what, idle ?? BodyIdleTimeout, total ?? BodyTotalTimeout, ct);
    }

    public static async Task<System.Text.Json.JsonElement> ReadJsonAsync(HttpResponseMessage response, string what, CancellationToken ct)
    {
        await using var s = await BodyAsync(response, what, ct).ConfigureAwait(false);
        using var doc = await System.Text.Json.JsonDocument.ParseAsync(s, cancellationToken: ct).ConfigureAwait(false);
        return doc.RootElement.Clone();
    }

    public static async Task<string> ReadStringAsync(HttpResponseMessage response, string what, CancellationToken ct)
    {
        await using var s = await BodyAsync(response, what, ct).ConfigureAwait(false);
        using var reader = new StreamReader(s);
        return await reader.ReadToEndAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Throws <see cref="SourceApiException"/> with status and path only (never bodies, which can echo credentials).</summary>
    public static void EnsureSuccess(HttpResponseMessage response, string what)
    {
        if (response.IsSuccessStatusCode) return;
        throw new SourceApiException($"{what} failed with HTTP {(int)response.StatusCode}.", response.StatusCode);
    }
}

/// <summary>
/// Read-only wrapper around a response body: every read must deliver within <c>idle</c>, and the whole body within
/// <c>total</c>. A time limit is reported as <see cref="SourceApiException"/> (a failed source), never as a
/// cancellation, which callers take for "shutting down".
/// </summary>
internal sealed class TimeoutReadStream(Stream inner, string what, TimeSpan idle, TimeSpan total, CancellationToken outer) : Stream
{
    private readonly CancellationTokenSource _cts = CancellationTokenSource.CreateLinkedTokenSource(outer);
    private readonly long _deadline = Environment.TickCount64 + (long)total.TotalMilliseconds;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var left = TimeSpan.FromMilliseconds(_deadline - Environment.TickCount64);
        if (left <= TimeSpan.Zero) throw Timeout();
        _cts.CancelAfter(left < idle ? left : idle);
        // The caller's own token still cancels as a cancellation; only our time limit becomes a source failure.
        using var reg = cancellationToken.CanBeCanceled && cancellationToken != outer ? cancellationToken.UnsafeRegister(static s => ((CancellationTokenSource)s!).Cancel(), _cts) : default;
        try
        {
            var n = await inner.ReadAsync(buffer, _cts.Token).ConfigureAwait(false);
            _cts.CancelAfter(System.Threading.Timeout.InfiniteTimeSpan);
            return n;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException
                                   && _cts.IsCancellationRequested && !outer.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw Timeout();
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    private SourceApiException Timeout() => new($"{what}: timed out while reading the response body.");

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _cts.Dispose(); inner.Dispose(); }
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        _cts.Dispose();
        await inner.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }
}

public sealed class SourceApiException(string message, HttpStatusCode? status = null) : Exception(message)
{
    public HttpStatusCode? Status { get; } = status;
}
