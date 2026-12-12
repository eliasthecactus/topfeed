using System.Text.Json;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Sources.Common;
using Microsoft.Extensions.Logging;

namespace TopFeed.Infrastructure.Sources.CrowdStrike;

/// <summary>
/// CrowdStrike Falcon: hosts via <c>devices-scroll</c> + entities (≤ 5'000 IDs per call), hidden hosts via the
/// hidden-devices query (→ disable signal), optional Discover applications.
/// </summary>
public sealed class CrowdStrikeAdapter(IHttpClientFactory httpFactory, FalconTokenCache tokens, ILogger<CrowdStrikeAdapter> logger) : ISourceAdapter
{
    public const int BatchSize = 5000;
    public const string DefaultBaseUrl = "https://api.crowdstrike.com";

    public IntegrationType Type => IntegrationType.CrowdStrike;

    public IReadOnlyList<SettingDescriptor> Settings { get; } =
    [
        new("baseUrl", "API base URL (region)", Required: false, Placeholder: DefaultBaseUrl,
            Help: "US-1 api.crowdstrike.com, US-2 api.us-2.crowdstrike.com, EU-1 api.eu-1.crowdstrike.com, US-GOV-1 api.laggar.gcw.crowdstrike.com"),
        new("clientId", "API client ID", Help: "Scopes: Hosts read, (optional) Assets/Discover read. Never Hosts write or RTR."),
        new("clientSecret", "API client secret", IsSecret: true),
        new("includeSoftware", "Import Discover applications", Required: false, Placeholder: "false"),
        new("softwareFilter", "Discover FQL filter", Required: false),
    ];

    public async Task<SourceFetchResult> FetchAsync(IntegrationConfig config, CancellationToken ct)
    {
        var api = Client(config);
        var integrationId = config.IntegrationIdOrKind();
        var warnings = new List<string>();
        var complete = true;

        var aids = await ScrollAsync(api, ct).ConfigureAwait(false);
        var records = new Dictionary<string, SourceRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in await EntitiesAsync(api, aids, ct).ConfigureAwait(false))
        {
            if (FalconMapper.Map(integrationId, d, hidden: false) is { } r) records[r.RecordId] = r;
        }

        try
        {
            var hiddenIds = await HiddenAsync(api, ct).ConfigureAwait(false);
            foreach (var d in await EntitiesAsync(api, hiddenIds, ct).ConfigureAwait(false))
            {
                if (FalconMapper.Map(integrationId, d, hidden: true) is { } r) records[r.RecordId] = r;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Without the hidden list, hidden hosts would look deleted: keep the deletion guard closed.
            complete = false;
            warnings.Add("Hidden hosts query failed: " + SafeError.Describe(ex));
            logger.LogWarning("Falcon {Integration}: hidden hosts query failed: {Error}", config.Name, SafeError.Describe(ex));
        }

        if (config.Flag("includeSoftware", false))
        {
            try
            {
                var filter = config.Setting("softwareFilter");
                var apps = await ApplicationsAsync(api, filter, ct).ConfigureAwait(false);
                // With a filter the list is only a part of what is installed. Reported as complete, everything the
                // filter leaves out would count as uninstalled and be removed from the device.
                foreach (var (aid, items) in apps)
                {
                    if (records.TryGetValue(aid, out var r)) records[aid] = r with { Software = new SoftwareReport(items, IsComplete: filter is null) };
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                warnings.Add("Discover applications failed: " + SafeError.Describe(ex));
                logger.LogWarning("Falcon {Integration}: Discover applications failed: {Error}", config.Name, SafeError.Describe(ex));
            }
        }

        logger.LogInformation("Falcon {Integration}: {Count} hosts", config.Name, records.Count);
        return new SourceFetchResult(records.Values.ToList(), complete, warnings);
    }

    /// <summary>Scroll cursor (string offset, expires after ~2 minutes, so pages are fetched back to back).</summary>
    private static async Task<List<string>> ScrollAsync(FalconClient api, CancellationToken ct)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? offset = null;
        while (true)
        {
            var q = $"devices/queries/devices-scroll/v1?limit={BatchSize}" + (offset is null ? "" : "&offset=" + Uri.EscapeDataString(offset));
            var page = await api.GetAsync(q, ct).ConfigureAwait(false);
            var batch = Ids(page);
            foreach (var id in batch) ids.Add(id);
            var pagination = page.Prop("meta")?.Prop("pagination");
            var next = pagination?.Str("offset");
            var total = pagination?.Long("total");
            if (batch.Count == 0 || next is null || next == offset || (total is not null && ids.Count >= total)) break;
            offset = next;
        }
        return ids.ToList();
    }

    private static async Task<List<string>> HiddenAsync(FalconClient api, CancellationToken ct)
    {
        var ids = new List<string>();
        for (var offset = 0; ; )
        {
            var page = await api.GetAsync($"devices/queries/devices-hidden/v1?limit={BatchSize}&offset={offset}", ct).ConfigureAwait(false);
            var batch = Ids(page);
            ids.AddRange(batch);
            offset += batch.Count;
            var total = page.Prop("meta")?.Prop("pagination")?.Long("total");
            // A page shorter than the limit ends the list only when the API gives no total: the server may cap the page size.
            if (batch.Count == 0 || (total is not null ? ids.Count >= total : batch.Count < BatchSize)) break;
        }
        return ids;
    }

    private static async Task<List<JsonElement>> EntitiesAsync(FalconClient api, IReadOnlyList<string> ids, CancellationToken ct)
    {
        var result = new List<JsonElement>(ids.Count);
        foreach (var chunk in ids.Chunk(BatchSize))
        {
            var page = await api.PostAsync("devices/entities/devices/v2", new { ids = chunk }, ct).ConfigureAwait(false);
            result.AddRange(page.Array("resources"));
        }
        return result;
    }

    private static async Task<Dictionary<string, List<SoftwareItem>>> ApplicationsAsync(FalconClient api, string? filter, CancellationToken ct)
    {
        var result = new Dictionary<string, List<SoftwareItem>>(StringComparer.OrdinalIgnoreCase);
        string? after = null;
        while (true)
        {
            var q = "discover/combined/applications/v1?limit=1000&facet=host_info"
                    + (filter is null ? "" : "&filter=" + Uri.EscapeDataString(filter))
                    + (after is null ? "" : "&after=" + Uri.EscapeDataString(after));
            var page = await api.GetAsync(q, ct).ConfigureAwait(false);
            var rows = page.Array("resources").ToList();
            foreach (var row in rows)
            {
                if (FalconMapper.MapApplication(row) is not { } m) continue;
                if (!result.TryGetValue(m.Aid, out var list)) result[m.Aid] = list = [];
                list.Add(m.Item);
            }
            var next = page.Prop("meta")?.Prop("pagination")?.Str("after");
            if (rows.Count == 0 || next is null || next == after) break;
            after = next;
        }
        return result;
    }

    private static List<string> Ids(JsonElement page) =>
        page.Array("resources").Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList();

    public async Task<ConnectionTestResult> TestAsync(IntegrationConfig config, CancellationToken ct)
    {
        try
        {
            var page = await Client(config).GetAsync("devices/queries/devices-scroll/v1?limit=1", ct).ConfigureAwait(false);
            var total = page.Prop("meta")?.Prop("pagination")?.Long("total");
            return new ConnectionTestResult(true, $"Connected to Falcon, {total?.ToString() ?? "?"} hosts.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return new ConnectionTestResult(false, "Falcon: " + SafeError.Describe(ex));
        }
    }

    private FalconClient Client(IntegrationConfig config) => new(
        httpFactory.CreateClient(SourceHttpClients.CrowdStrike), tokens,
        SettingsExtensions.BaseUri(config.Setting("baseUrl") ?? DefaultBaseUrl),
        config.RequiredSetting("clientId"), config.RequiredSecret("clientSecret"));
}
