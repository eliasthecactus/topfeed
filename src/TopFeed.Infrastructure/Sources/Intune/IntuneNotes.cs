using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using TopFeed.Infrastructure.Sources.Common;

namespace TopFeed.Infrastructure.Sources.Intune;

/// <summary>
/// The notes an administrator wrote on Intune devices. Graph returns them only for one device at a time
/// (<c>managedDevices/{id}?$select=notes</c>), never in the list, so they are read in JSON batches.
/// </summary>
internal static class IntuneNotes
{
    /// <summary>Graph takes at most 20 requests in one batch.</summary>
    public const int BatchSize = 20;
    /// <summary>Batches at the same time. Stays below Intune's limit (2'000 requests per app in 20 seconds).</summary>
    private const int Parallel = 2;

    /// <param name="Notes">Device ID to notes, only for devices that have some.</param>
    /// <param name="Unread">Devices whose notes could not be read: unknown, not empty.</param>
    /// <param name="Error">Why, for the first failure.</param>
    public sealed record Result(IReadOnlyDictionary<string, string> Notes, IReadOnlySet<string> Unread, string? Error);

    public static async Task<Result> FetchAsync(GraphClient graph, IReadOnlyCollection<string> deviceIds, CancellationToken ct)
    {
        var notes = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var read = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        string? error = null;
        var stop = false;

        await System.Threading.Tasks.Parallel.ForEachAsync(deviceIds.Distinct(StringComparer.Ordinal).Chunk(BatchSize),
            new ParallelOptions { MaxDegreeOfParallelism = Parallel, CancellationToken = ct }, async (chunk, token) =>
            {
                // A batch that failed as a whole (permission, outage) would fail for the next devices too. One device that
                // fails on its own does not stop the others.
                if (Volatile.Read(ref stop)) return;
                try
                {
                    if (await ReadBatchAsync(graph, chunk, notes, read, token).ConfigureAwait(false) is { } status)
                        Interlocked.CompareExchange(ref error, $"Graph answered HTTP {status} for a device", null);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    Interlocked.CompareExchange(ref error, SafeError.Describe(ex), null);
                    Volatile.Write(ref stop, true);
                }
            }).ConfigureAwait(false);

        return new Result(notes, deviceIds.Where(id => !read.ContainsKey(id)).ToHashSet(StringComparer.Ordinal), error);
    }

    /// <summary>Reads one batch; throttled devices are asked again. Returns the HTTP status of a device that failed for good, or null.</summary>
    private static async Task<int?> ReadBatchAsync(GraphClient graph, IReadOnlyList<string> ids, ConcurrentDictionary<string, string> notes,
        ConcurrentDictionary<string, bool> read, CancellationToken ct)
    {
        int? failed = null;
        var open = ids.ToList();
        for (var attempt = 1; open.Count > 0; attempt++)
        {
            var body = new
            {
                // The answers can come in any order; the request ID (the position) tells which device one belongs to.
                requests = open.Select((id, i) => new
                {
                    id = i.ToString(CultureInfo.InvariantCulture),
                    method = "GET",
                    url = $"/deviceManagement/managedDevices/{Uri.EscapeDataString(id)}?$select=id,notes",
                }).ToList(),
            };
            var answer = await graph.PostAsync(new Uri(GraphClient.BaseUri, "$batch"), body, ct).ConfigureAwait(false);

            var throttled = new List<string>();
            var wait = TimeSpan.Zero;
            foreach (var r in answer.Array("responses"))
            {
                if (!int.TryParse(r.Str("id"), NumberStyles.None, CultureInfo.InvariantCulture, out var i) || i >= open.Count) continue;
                var id = open[i];
                var status = r.TryGetProperty("status", out var s) && s.TryGetInt32(out var code) ? code : 0;
                switch (status)
                {
                    case (int)HttpStatusCode.OK:
                        read[id] = true;
                        if (r.TryGetProperty("body", out var b) && b.ValueKind == JsonValueKind.Object && b.Str("notes") is { } text) notes[id] = text;
                        break;
                    case (int)HttpStatusCode.TooManyRequests or (int)HttpStatusCode.ServiceUnavailable:
                        throttled.Add(id);
                        if (RetryAfter(r) is { } w && w > wait) wait = w;
                        break;
                    case (int)HttpStatusCode.NotFound:
                        break; // Removed from Intune since the list was read: unread, but no failure.
                    default:
                        failed ??= status;
                        break;
                }
            }

            if (throttled.Count == 0) break;
            if (attempt >= HttpSend.MaxAttempts) throw new SourceApiException("Graph still throttles the requests for notes.", HttpStatusCode.TooManyRequests);
            if (wait == TimeSpan.Zero) wait = TimeSpan.FromSeconds(Math.Pow(2, attempt));
            await HttpSend.Delay(wait > MaxWait ? MaxWait : wait, ct).ConfigureAwait(false);
            open = throttled;
        }
        return failed;
    }

    private static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(2);

    private static TimeSpan? RetryAfter(JsonElement response)
    {
        if (!response.TryGetProperty("headers", out var headers) || headers.ValueKind != JsonValueKind.Object) return null;
        foreach (var h in headers.EnumerateObject())
            if (string.Equals(h.Name, "Retry-After", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(h.Value.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
                return TimeSpan.FromSeconds(seconds);
        return null;
    }
}
