using System.IO.Compression;
using System.Text.Json;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Sources.Common;

namespace TopFeed.Infrastructure.Sources.Intune;

/// <summary>
/// Discovered apps via the Intune reports export API (<c>AppInvRawData</c>): create job, poll, download ZIP, parse CSV.
/// Per-device <c>detectedApps</c> is not viable at fleet scale.
/// </summary>
internal static class IntuneSoftwareReport
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

    public static async Task<IReadOnlyDictionary<string, List<SoftwareItem>>> FetchAsync(GraphClient graph, TimeSpan timeout, CancellationToken ct)
    {
        var job = await graph.PostAsync(new Uri(GraphClient.BaseUri, "deviceManagement/reports/exportJobs"),
            new { reportName = "AppInvRawData", format = "csv" }, ct).ConfigureAwait(false);
        var id = job.Str("id") ?? throw new SourceApiException("Report export job returned no id.");

        var deadline = DateTimeOffset.UtcNow + timeout;
        string? url = job.Str("url");
        var status = job.Str("status");
        // "completed" without a download link yet: keep asking. An empty result would look like devices without software.
        while (!string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(url))
        {
            if (string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase)) throw new SourceApiException("Report export job failed.");
            if (DateTimeOffset.UtcNow > deadline) throw new SourceApiException("Report export job timed out.");
            await HttpSend.Delay(PollInterval, ct).ConfigureAwait(false);
            var poll = await graph.GetAsync(new Uri(GraphClient.BaseUri, $"deviceManagement/reports/exportJobs('{Uri.EscapeDataString(id)}')"), ct).ConfigureAwait(false);
            status = poll.Str("status");
            url = poll.Str("url");
        }
        if (!Uri.TryCreate(url, UriKind.Absolute, out var downloadUri) || downloadUri.Scheme != Uri.UriSchemeHttps)
            throw new SourceApiException("Report export job returned an invalid download URL.");
        await using var zip = await graph.DownloadAsync(downloadUri, ct).ConfigureAwait(false);
        return await ParseZipAsync(zip, ct).ConfigureAwait(false);
    }

    public static async Task<IReadOnlyDictionary<string, List<SoftwareItem>>> ParseZipAsync(Stream zip, CancellationToken ct)
    {
        var result = new Dictionary<string, List<SoftwareItem>>(StringComparer.OrdinalIgnoreCase);
        using var archive = new ZipArchive(zip, ZipArchiveMode.Read, leaveOpen: true);
        foreach (var entry in archive.Entries.Where(e => e.Name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)))
        {
            await using var s = entry.Open();
            using var reader = new StreamReader(s);
            await foreach (var row in Csv.ReadAsync(reader, ct).ConfigureAwait(false))
            {
                var device = Get(row, "DeviceId");
                var name = Get(row, "ApplicationName");
                if (device is null || name is null) continue;
                var item = new SoftwareItem(name, Get(row, "ApplicationVersion") ?? Get(row, "ApplicationShortVersion"), Get(row, "ApplicationPublisher"),
                    Architecture: Get(row, "Platform") is { } p && p.Contains("x86", StringComparison.OrdinalIgnoreCase) ? "x86" : null);
                if (!result.TryGetValue(device, out var list)) result[device] = list = [];
                list.Add(item);
            }
        }
        return result;
    }

    private static string? Get(IReadOnlyDictionary<string, string> row, string key) =>
        row.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;
}
