using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Threading.RateLimiting;
using TopFeed.Infrastructure.Integrations;

namespace TopFeed.Infrastructure.Topdesk;

/// <summary>
/// Client-side throttling for TOPdesk (spec 7.2): token bucket (default 5 requests/s), at most N concurrent requests
/// (default 4) and <c>429</c> handling with <c>Retry-After</c>. TOPdesk only has a fair-use policy without published
/// numbers, so we never rely on server-side 429 alone. One instance per TOPdesk integration (see
/// <see cref="TopdeskThrottleRegistry"/>), shared by all clients of that integration.
/// </summary>
public sealed class TopdeskRequestThrottle : IDisposable
{
    private readonly TokenBucketRateLimiter _bucket;
    private readonly ConcurrencyLimiter _concurrency;
    private readonly int _max429Retries;
    private readonly TimeSpan _maxRetryAfter;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly TimeProvider _time;
    private long _throttledResponses;

    public double RequestsPerSecond { get; }
    public int MaxConcurrency { get; }

    /// <summary>Number of 429 responses received so far (for health/metrics).</summary>
    public long ThrottledResponses => Interlocked.Read(ref _throttledResponses);

    public TopdeskRequestThrottle(
        double requestsPerSecond = 5,
        int maxConcurrency = 4,
        int max429Retries = 5,
        TimeSpan? maxRetryAfter = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        TimeProvider? timeProvider = null)
    {
        if (!double.IsFinite(requestsPerSecond) || requestsPerSecond <= 0 || requestsPerSecond > 100_000)
            throw new ArgumentOutOfRangeException(nameof(requestsPerSecond));
        if (maxConcurrency < 1) throw new ArgumentOutOfRangeException(nameof(maxConcurrency));
        RequestsPerSecond = requestsPerSecond;
        MaxConcurrency = maxConcurrency;
        _max429Retries = Math.Max(0, max429Retries);
        _maxRetryAfter = maxRetryAfter ?? TimeSpan.FromSeconds(60);
        _time = timeProvider ?? TimeProvider.System;
        _delay = delay ?? ((d, ct) => Task.Delay(d, _time, ct));

        // One token every 1/rps seconds, burst of at most one second's worth of requests.
        var period = TimeSpan.FromSeconds(1.0 / requestsPerSecond);
        if (period <= TimeSpan.Zero) period = TimeSpan.FromTicks(1);
        _bucket = new TokenBucketRateLimiter(new TokenBucketRateLimiterOptions
        {
            TokenLimit = Math.Max(1, (int)Math.Ceiling(requestsPerSecond)),
            TokensPerPeriod = 1,
            ReplenishmentPeriod = period,
            AutoReplenishment = true,
            QueueLimit = 100_000,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
        });
        _concurrency = new ConcurrencyLimiter(new ConcurrencyLimiterOptions
        {
            PermitLimit = maxConcurrency,
            QueueLimit = 100_000,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
        });
    }

    public static TopdeskRequestThrottle FromConfig(IntegrationConfig config) =>
        new(Math.Clamp(ParseDouble(config.Setting("requestsPerSecond"), 5), 0.1, 100),
            Math.Clamp(ParseInt(config.Setting("maxConcurrency"), 4), 1, 64));

    /// <summary>
    /// Sends one request through the limiter. <paramref name="send"/> is called once per attempt and must build a fresh
    /// <see cref="HttpRequestMessage"/> each time. A 429 is retried (for every HTTP method, because the server did not
    /// process the request) after <c>Retry-After</c>, capped; after the last retry the 429 response is returned.
    /// </summary>
    public async Task<HttpResponseMessage> SendAsync(Func<CancellationToken, Task<HttpResponseMessage>> send, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            HttpResponseMessage response;
            // Acquire concurrency first, then the token-bucket permit right before sending so queued requests cannot burst.
            using (var slot = await _concurrency.AcquireAsync(1, ct).ConfigureAwait(false))
            {
                if (!slot.IsAcquired) throw new InvalidOperationException("TOPdesk concurrency limiter queue is full.");
                using (var token = await _bucket.AcquireAsync(1, ct).ConfigureAwait(false))
                {
                    if (!token.IsAcquired) throw new InvalidOperationException("TOPdesk rate limiter queue is full.");
                }
                response = await send(ct).ConfigureAwait(false);
            }

            if (response.StatusCode != HttpStatusCode.TooManyRequests) return response;
            Interlocked.Increment(ref _throttledResponses);
            if (attempt >= _max429Retries) return response;

            var wait = RetryAfter(response, attempt);
            response.Dispose();
            await _delay(wait, ct).ConfigureAwait(false);
        }
    }

    internal TimeSpan RetryAfter(HttpResponseMessage response, int attempt)
    {
        TimeSpan wait;
        var header = response.Headers.RetryAfter;
        if (header?.Delta is { } delta) wait = delta;
        else if (header?.Date is { } date) wait = date - _time.GetUtcNow();
        else wait = TimeSpan.FromSeconds(Math.Pow(2, attempt)); // 1, 2, 4, 8 ... seconds
        if (wait < TimeSpan.Zero) wait = TimeSpan.Zero;
        return wait > _maxRetryAfter ? _maxRetryAfter : wait;
    }

    internal static double ParseDouble(string? s, double fallback) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) && v > 0 ? v : fallback;

    internal static int ParseInt(string? s, int fallback) =>
        int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : fallback;

    public void Dispose()
    {
        _bucket.Dispose();
        _concurrency.Dispose();
    }
}

/// <summary>
/// Keeps one <see cref="TopdeskRequestThrottle"/> per integration for the lifetime of the process, so the limit holds
/// across clients created per sync run (HttpClientFactory rotates handlers, so the limiter must not live in a handler).
/// </summary>
public sealed class TopdeskThrottleRegistry : IDisposable
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, (double Rps, int Conc, TopdeskRequestThrottle Throttle)> _throttles = new(StringComparer.Ordinal);
    private readonly List<TopdeskRequestThrottle> _retired = [];

    public long Responses
    {
        get { lock (_gate) return _throttles.Values.Sum(t => t.Throttle.ThrottledResponses) + _retired.Sum(t => t.ThrottledResponses); }
    }

    public TopdeskRequestThrottle Get(IntegrationConfig config)
    {
        var rps = Math.Clamp(TopdeskRequestThrottle.ParseDouble(config.Setting("requestsPerSecond"), 5), 0.1, 100);
        var conc = Math.Clamp(TopdeskRequestThrottle.ParseInt(config.Setting("maxConcurrency"), 4), 1, 64);
        TopdeskRequestThrottle current;
        lock (_gate)
        {
            if (_throttles.TryGetValue(config.Id, out var existing) && existing.Rps == rps && existing.Conc == conc)
                return existing.Throttle;
            if (existing.Throttle is not null) _retired.Add(existing.Throttle);
            current = new TopdeskRequestThrottle(rps, conc);
            _throttles[config.Id] = (rps, conc, current);
        }
        // The replaced throttle is not disposed now: a run that started before the settings changed still uses it.
        // It is disposed with the registry (settings change rarely, so only a few are kept).
        return current;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var entry in _throttles.Values) entry.Throttle.Dispose();
            foreach (var t in _retired) t.Dispose();
            _throttles.Clear();
            _retired.Clear();
        }
    }
}
