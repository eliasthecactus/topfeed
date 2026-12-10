using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using TopFeed.Infrastructure.Topdesk;

namespace TopFeed.Topdesk.Tests;

public class ThrottleTests
{
    private static Task<HttpResponseMessage> Ok(CancellationToken _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));

    [Fact]
    public async Task Token_bucket_limits_requests_per_second()
    {
        using var throttle = new TopdeskRequestThrottle(requestsPerSecond: 20, maxConcurrency: 50);
        var sw = Stopwatch.StartNew();
        // Burst of 20, then one token every 50 ms: 10 more need >= ~500 ms.
        await Task.WhenAll(Enumerable.Range(0, 30).Select(_ => throttle.SendAsync(Ok, CancellationToken.None)));
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds >= 400, $"30 requests at 20/s finished in {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task Concurrency_is_capped()
    {
        using var throttle = new TopdeskRequestThrottle(requestsPerSecond: 10_000, maxConcurrency: 4);
        var current = 0;
        var max = 0;
        async Task<HttpResponseMessage> Send(CancellationToken ct)
        {
            var now = Interlocked.Increment(ref current);
            InterlockedMax(ref max, now);
            await Task.Delay(30, ct);
            Interlocked.Decrement(ref current);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
        await Task.WhenAll(Enumerable.Range(0, 24).Select(_ => throttle.SendAsync(Send, CancellationToken.None)));
        Assert.InRange(max, 1, 4);
    }

    [Fact]
    public async Task Retries_429_after_Retry_After()
    {
        var waits = new List<TimeSpan>();
        using var throttle = new TopdeskRequestThrottle(1000, 4, delay: (d, _) => { waits.Add(d); return Task.CompletedTask; });
        var calls = 0;
        var response = await throttle.SendAsync(_ =>
        {
            calls++;
            if (calls == 1)
            {
                var r = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(3));
                return Task.FromResult(r);
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }, CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, calls);
        Assert.Equal([TimeSpan.FromSeconds(3)], waits);
        Assert.Equal(1, throttle.ThrottledResponses);
    }

    [Fact]
    public async Task Gives_up_after_max_retries_and_caps_wait()
    {
        var waits = new List<TimeSpan>();
        using var throttle = new TopdeskRequestThrottle(1000, 4, max429Retries: 2, maxRetryAfter: TimeSpan.FromSeconds(60),
            delay: (d, _) => { waits.Add(d); return Task.CompletedTask; });
        var calls = 0;
        var response = await throttle.SendAsync(_ =>
        {
            calls++;
            var r = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromHours(1));
            return Task.FromResult(r);
        }, CancellationToken.None);

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal(3, calls);
        Assert.All(waits, w => Assert.Equal(TimeSpan.FromSeconds(60), w));
    }

    [Fact]
    public async Task Without_Retry_After_uses_exponential_backoff()
    {
        var waits = new List<TimeSpan>();
        using var throttle = new TopdeskRequestThrottle(1000, 4, max429Retries: 3, delay: (d, _) => { waits.Add(d); return Task.CompletedTask; });
        await throttle.SendAsync(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)), CancellationToken.None);
        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)], waits);
    }

    [Fact]
    public void Registry_shares_throttle_per_integration_and_reads_settings()
    {
        using var registry = new TopdeskThrottleRegistry();
        var cfg = TestConfig.Topdesk(new() { ["requestsPerSecond"] = "2.5", ["maxConcurrency"] = "2" });
        var a = registry.Get(cfg);
        Assert.Same(a, registry.Get(cfg));
        Assert.Equal(2.5, a.RequestsPerSecond);
        Assert.Equal(2, a.MaxConcurrency);
        var defaults = registry.Get(TestConfig.Topdesk() with { Id = "other" });
        Assert.Equal(5, defaults.RequestsPerSecond);
        Assert.Equal(4, defaults.MaxConcurrency);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while ((seen = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, seen) != seen) { }
    }
}
