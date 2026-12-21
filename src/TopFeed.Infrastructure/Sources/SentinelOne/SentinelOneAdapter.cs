using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Sources.Common;

namespace TopFeed.Infrastructure.Sources.SentinelOne;

/// <summary>
/// SentinelOne management API 2.1: agents page by page (cursor), decommissioned agents with a second query, and the
/// installed applications if switched on (one request per agent). Only GET requests are sent.
/// </summary>
public sealed class SentinelOneAdapter(IHttpClientFactory httpFactory, ILogger<SentinelOneAdapter> logger) : ISourceAdapter
{
    public const int PageSize = 500;
    /// <summary>Requests for installed applications at the same time.</summary>
    private const int ApplicationParallelism = 4;
    /// <summary>After this many failed requests the applications are given up for this run.</summary>
    private const int MaxApplicationFailures = 5;
    private const string Keep = "keep", LeaveOut = "leave_out";

    public IntegrationType Type => IntegrationType.SentinelOne;

    public IReadOnlyList<SettingDescriptor> Settings { get; } =
    [
        new("baseUrl", "Console URL", Placeholder: "https://example.sentinelone.net", Help: "The address of your SentinelOne management console."),
        new("apiToken", "API token", IsSecret: true, Help: "Of a service user with the role Viewer. It expires on the date chosen when it was created."),
        new("decommissioned", "Decommissioned agents", Required: false,
            Options: [new(Keep, "Keep, with the date they were last active"), new(LeaveOut, "Leave out")],
            Help: "SentinelOne can decommission agents by itself when they are offline for a while, so this alone does not mark a device as inactive."),
        new("includeSoftware", "Import installed applications", Required: false, Placeholder: "false",
            Help: "One request per agent in every run. With many agents, choose a longer interval."),
    ];

    public async Task<SourceFetchResult> FetchAsync(IntegrationConfig config, CancellationToken ct)
    {
        var integrationId = config.IntegrationIdOrKind();
        var warnings = new List<string>();
        var complete = true;
        var keep = !string.Equals(config.Setting("decommissioned"), LeaveOut, StringComparison.OrdinalIgnoreCase);
        var records = new Dictionary<string, SourceRecord>(StringComparer.Ordinal);

        void Add(IEnumerable<JsonElement> agents)
        {
            foreach (var a in agents)
            {
                if (a.Bool("isDecommissioned") == true && !keep) continue;
                if (SentinelOneMapper.Map(integrationId, a) is { } r) records[r.RecordId] = r;
            }
        }

        Add(await AgentsAsync(config, "", ct).ConfigureAwait(false));
        if (keep)
        {
            // The plain list may leave decommissioned agents out.
            try { Add(await AgentsAsync(config, "&isDecommissioned=true", ct).ConfigureAwait(false)); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // Without them, decommissioned agents would look deleted: keep the deletion guard closed.
                complete = false;
                warnings.Add("Decommissioned agents could not be read: " + SafeError.Describe(ex));
                logger.LogWarning("SentinelOne {Integration}: decommissioned agents could not be read: {Error}", config.Name, SafeError.Describe(ex));
            }
        }

        if (config.Flag("includeSoftware", false)) await AddSoftwareAsync(config, records, warnings, ct).ConfigureAwait(false);

        logger.LogInformation("SentinelOne {Integration}: {Count} agents", config.Name, records.Count);
        return new SourceFetchResult(records.Values.ToList(), complete, warnings);
    }

    private async Task<List<JsonElement>> AgentsAsync(IntegrationConfig config, string filter, CancellationToken ct)
    {
        var result = new List<JsonElement>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        while (true)
        {
            var page = await GetAsync(config, $"agents?limit={PageSize}{filter}" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)), ct).ConfigureAwait(false);
            if (page.Prop("data") is not { ValueKind: JsonValueKind.Array } data)
                throw new SourceApiException("SentinelOne: the answer contains no list of agents.");
            result.AddRange(data.EnumerateArray());
            cursor = page.Prop("pagination")?.Str("nextCursor");
            if (cursor is null) return result;
            // Ending here quietly would pass off a part of the agents as all of them.
            if (!seen.Add(cursor)) throw new SourceApiException("SentinelOne: the list of agents repeats itself.");
        }
    }

    /// <summary>An agent whose applications cannot be read keeps the software known so far.</summary>
    private async Task AddSoftwareAsync(IntegrationConfig config, Dictionary<string, SourceRecord> records, List<string> warnings, CancellationToken ct)
    {
        var failures = 0;
        string? error = null;
        var reports = new System.Collections.Concurrent.ConcurrentDictionary<string, SoftwareReport>(StringComparer.Ordinal);
        var ids = records.Values.Where(r => r.Field(SentinelOneMapper.StateField) is null).Select(r => r.RecordId).ToList();
        await Parallel.ForEachAsync(ids, new ParallelOptions { MaxDegreeOfParallelism = ApplicationParallelism, CancellationToken = ct }, async (id, token) =>
        {
            if (Volatile.Read(ref failures) >= MaxApplicationFailures) return;
            try
            {
                var page = await GetAsync(config, "agents/applications?ids=" + Uri.EscapeDataString(id), token).ConfigureAwait(false);
                if (page.Prop("data") is not { ValueKind: JsonValueKind.Array } data)
                    throw new SourceApiException("SentinelOne: the answer contains no list of applications.");
                // No documented paging. If the API ever pages the list, the first page must not count as everything.
                var whole = page.Prop("pagination")?.Str("nextCursor") is null;
                reports[id] = new SoftwareReport(data.EnumerateArray().Select(SentinelOneMapper.MapApplication).OfType<SoftwareItem>().ToList(), IsComplete: whole);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                Interlocked.Increment(ref failures);
                Volatile.Write(ref error, SafeError.Describe(ex));
            }
        }).ConfigureAwait(false);
        foreach (var (id, report) in reports) records[id] = records[id] with { Software = report };
        if (failures == 0) return;
        warnings.Add($"Installed applications read for {reports.Count} of {ids.Count} agents: {error}");
        logger.LogWarning("SentinelOne {Integration}: applications read for {Read} of {Count} agents: {Error}", config.Name, reports.Count, ids.Count, error);
    }

    public async Task<ConnectionTestResult> TestAsync(IntegrationConfig config, CancellationToken ct)
    {
        try
        {
            var page = await GetAsync(config, "agents?limit=1", ct).ConfigureAwait(false);
            if (page.Prop("data") is not { ValueKind: JsonValueKind.Array }) return new ConnectionTestResult(false, "SentinelOne: the answer contains no list of agents.");
            return new ConnectionTestResult(true, page.Prop("pagination")?.Long("totalItems") is { } n ? $"Connected to SentinelOne, {n} agents." : "Connected to SentinelOne.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return new ConnectionTestResult(false, SafeError.Describe(ex));
        }
    }

    private async Task<JsonElement> GetAsync(IntegrationConfig config, string pathAndQuery, CancellationToken ct)
    {
        var uri = new Uri(SettingsExtensions.BaseUri(config.RequiredSetting("baseUrl")), "web/api/v2.1/" + pathAndQuery);
        var token = config.RequiredSecret("apiToken");
        using var res = await HttpSend.WithRetryAfterAsync(httpFactory.CreateClient(SourceHttpClients.SentinelOne), () =>
        {
            var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.Authorization = new AuthenticationHeaderValue("ApiToken", token);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            return req;
        }, ct).ConfigureAwait(false);
        var what = "SentinelOne GET " + pathAndQuery.Split('?')[0];
        if (res.StatusCode == HttpStatusCode.Unauthorized)
            throw new SourceApiException($"{what} failed with HTTP 401: the API token is wrong or has expired.", res.StatusCode);
        HttpSend.EnsureSuccess(res, what);
        return await HttpSend.ReadJsonAsync(res, what, ct).ConfigureAwait(false);
    }
}
