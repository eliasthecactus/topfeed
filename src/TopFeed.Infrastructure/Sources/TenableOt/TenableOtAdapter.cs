using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Sources.Common;

namespace TopFeed.Infrastructure.Sources.TenableOt;

/// <summary>
/// Tenable OT Security (Industrial Core Platform or Enterprise Manager): all assets that are not hidden, through the
/// GraphQL API, page by page. Only a query is sent, never a mutation.
/// </summary>
public sealed class TenableOtAdapter(IHttpClientFactory httpFactory, ILogger<TenableOtAdapter> logger) : ISourceAdapter
{
    public const int PageSize = 200;
    private const string All = "all", OtOnly = "ot";

    private const string AssetsQuery = """
        query assets($filter: AssetExpressionsParams, $sort: [AssetSortParams!]!, $first: Int, $after: String) {
          assets(filter: $filter, sort: $sort, first: $first, after: $after) {
            totalCount
            pageInfo { hasNextPage endCursor }
            nodes {
              id name type category vendor model family serial os firmwareVersion description location purdueLevel criticality lastSeen
              risk { totalRisk }
              ips(first: 50) { nodes }
              networkInterfaces(first: 50) { nodes { mac ips(first: 20) { nodes { ip } } } }
            }
          }
        }
        """;

    private const string CountQuery = """
        query assets($filter: AssetExpressionsParams, $sort: [AssetSortParams!]!) {
          assets(filter: $filter, sort: $sort, first: 1) { totalCount nodes { id serial } }
        }
        """;

    public IntegrationType Type => IntegrationType.TenableOt;

    public IReadOnlyList<SettingDescriptor> Settings { get; } =
    [
        new("baseUrl", "Tenable OT Security URL", Placeholder: "https://tenable-ot.corp.example.ch", Help: "The address of the web console (ICP or Enterprise Manager), https only."),
        new("apiKey", "API key", IsSecret: true, Help: "Of a user with the role Read Only. It is valid for at most 365 days."),
        new("assets", "Assets to read", Required: false,
            Options: [new(All, "All"), new(OtOnly, "Only controllers and IoT (no computers, servers or network devices)")]),
        new("includeModules", "Modules in a rack", Required: false,
            Options: [new("false", "Leave out"), new("true", "Read as devices of their own")],
            Help: "Backplane, power supply, I/O and communication modules. The controller itself is always read."),
    ];

    public async Task<SourceFetchResult> FetchAsync(IntegrationConfig config, CancellationToken ct)
    {
        var integrationId = config.IntegrationIdOrKind();
        var otOnly = string.Equals(config.Setting("assets"), OtOnly, StringComparison.OrdinalIgnoreCase);
        var modules = config.Flag("includeModules", false);
        var records = new Dictionary<string, SourceRecord>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? after = null;
        while (true)
        {
            var assets = await QueryAsync(config, AssetsQuery, new Dictionary<string, object?> { ["filter"] = NotHidden, ["sort"] = ById, ["first"] = PageSize, ["after"] = after }, ct).ConfigureAwait(false);
            if (assets.Prop("nodes") is not { ValueKind: JsonValueKind.Array } nodes)
                throw new SourceApiException("Tenable OT: the answer contains no list of assets.");
            foreach (var a in nodes.EnumerateArray())
            {
                if (otOnly && a.Str("category") == "NetworkAssetsCategory") continue;
                if (!modules && TenableOtMapper.IsModule(a.Str("type"))) continue;
                if (TenableOtMapper.Map(integrationId, a) is { } r) records[r.RecordId] = r;
            }
            var info = assets.Prop("pageInfo");
            if (info?.Bool("hasNextPage") != true) break;
            // Ending here quietly would pass off a part of the assets as all of them.
            after = info?.Str("endCursor");
            if (after is null || !seen.Add(after)) throw new SourceApiException("Tenable OT: the list of assets cannot be read to its end.");
        }
        logger.LogInformation("Tenable OT {Integration}: {Count} assets", config.Name, records.Count);
        return SourceFetchResult.Complete(records.Values.ToList());
    }

    public async Task<ConnectionTestResult> TestAsync(IntegrationConfig config, CancellationToken ct)
    {
        try
        {
            var assets = await QueryAsync(config, CountQuery, new Dictionary<string, object?> { ["filter"] = NotHidden, ["sort"] = ById }, ct).ConfigureAwait(false);
            return new ConnectionTestResult(true, $"Connected to Tenable OT Security, {assets.Long("totalCount")?.ToString() ?? "?"} assets.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return new ConnectionTestResult(false, SafeError.Describe(ex));
        }
    }

    private static readonly object NotHidden = new { op = "Equal", field = "hidden", values = "false" };
    private static readonly object ById = new[] { new { field = "id", direction = "AscNullLast" } };

    /// <summary>Sends a query and returns <c>data.assets</c>. GraphQL reports errors with HTTP 200.</summary>
    private async Task<JsonElement> QueryAsync(IntegrationConfig config, string query, Dictionary<string, object?> variables, CancellationToken ct)
    {
        var uri = new Uri(SettingsExtensions.BaseUri(config.RequiredSetting("baseUrl")), "graphql");
        var key = config.RequiredSecret("apiKey");
        var body = JsonSerializer.Serialize(new { query, variables });
        using var res = await HttpSend.WithRetryAfterAsync(httpFactory.CreateClient(SourceHttpClients.TenableOt), () =>
        {
            var req = new HttpRequestMessage(HttpMethod.Post, uri) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            // The value "key=..." is no standard header form.
            req.Headers.TryAddWithoutValidation("X-APIKeys", "key=" + key.Trim());
            return req;
        }, ct).ConfigureAwait(false);
        if (res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new SourceApiException($"Tenable OT refused the API key (HTTP {(int)res.StatusCode}): it is wrong, has expired or may not read assets.", res.StatusCode);
        HttpSend.EnsureSuccess(res, "Tenable OT query");
        var root = await HttpSend.ReadJsonAsync(res, "Tenable OT query", ct).ConfigureAwait(false);
        if (root.Array("errors").FirstOrDefault() is { ValueKind: JsonValueKind.Object } error)
        {
            // Names the field an older version does not know. The key is only in the header, so it cannot be in here.
            var message = error.Str("message") ?? "no message";
            throw new SourceApiException("Tenable OT refused the query: " + (message.Length > 200 ? message[..200] : message));
        }
        return root.Prop("data")?.Prop("assets") ?? throw new SourceApiException("Tenable OT: the answer contains no assets.");
    }
}
