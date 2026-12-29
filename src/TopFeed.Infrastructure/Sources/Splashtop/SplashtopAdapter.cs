using System.Net.Http.Headers;
using System.Text.Json;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Sources.Common;
using Microsoft.Extensions.Logging;

namespace TopFeed.Infrastructure.Sources.Splashtop;

/// <summary>
/// Splashtop computers: from the On-Prem gateway's Open API (API client, OAuth client credentials, optional inventory for
/// serial numbers), from the cloud Open API (endpoint path configurable because the docs are unverified) or, when
/// <c>csvPath</c> is set, from a console CSV export.
/// </summary>
public sealed class SplashtopAdapter(IHttpClientFactory httpFactory, ILogger<SplashtopAdapter> logger) : ISourceAdapter
{
    public const string DefaultBaseUrl = "https://webapi.splashtop.com";
    public const string DefaultPathTemplate = "/api/open/v1/teams/{teamId}/computers?page={page}&per_page={pageSize}";
    public const int DefaultPageSize = 100;
    /// <summary>Upper bound of pages read in one run (guards against an endless list).</summary>
    internal int MaxPages { get; init; } = 10_000;

    /// <summary>The gateway returns at most this many computers in one list (no paging): a full list may be cut off.</summary>
    public const int OnPremListLimit = 4096;
    /// <summary>Computers whose inventory the connection test reads.</summary>
    private const int ProbeSize = 100;
    /// <summary>IDs per inventory request (gateway limit).</summary>
    public const int InventoryBatch = 1000;
    private const string OnPrem = "onprem", Cloud = "cloud";
    private static readonly (string, string) IsOnPrem = ("deployment", OnPrem), IsCloud = ("deployment", Cloud);

    public IntegrationType Type => IntegrationType.Splashtop;

    public IReadOnlyList<SettingDescriptor> Settings { get; } =
    [
        new("deployment", "Splashtop", Required: false, Options: [new(Cloud, "Splashtop cloud (webapi.splashtop.com)"), new(OnPrem, "Splashtop On-Prem gateway")]),
        new("gatewayUrl", "Gateway URL", Required: false, Placeholder: "https://splashtop.corp.example.ch",
            Help: "The address of the gateway's web console, https only. A port other than 443 goes into the URL.", ShowWhen: IsOnPrem),
        new("clientId", "API client ID", Required: false, ShowWhen: IsOnPrem),
        new("clientSecret", "API client secret", IsSecret: true, Required: false, ShowWhen: IsOnPrem),
        new("readInventory", "Inventory", Required: false, ShowWhen: IsOnPrem,
            Options: [new("true", "Read (gateway 3.38 or later)"), new("false", "Do not read")],
            Help: "Serial number, hardware, operating system, domain and last user. Without a serial number, a computer is linked automatically only if its name and MAC address both match; otherwise you confirm it on the Devices page. Software is not read."),
        new("baseUrl", "API base URL", Required: false, Placeholder: DefaultBaseUrl, ShowWhen: IsCloud),
        new("teamId", "Team ID", Required: false, ShowWhen: IsCloud),
        new("pathTemplate", "Computer list path", Required: false, Placeholder: DefaultPathTemplate,
            Help: "Placeholders {teamId}, {page} (1-based), {pageSize}. Without {page} only one request is made.", ShowWhen: IsCloud),
        new("pageSize", "Page size", Required: false, Placeholder: "100", ShowWhen: IsCloud),
        new("apiToken", "API token (read-only)", IsSecret: true, Required: false, ShowWhen: IsCloud),
        new("csvPath", "CSV export file (fallback instead of API)", Required: false, Placeholder: "/data/splashtop/computers.csv"),
        new(SplashtopLinks.SessionSetting, "Link that starts a session", Required: false, Placeholder: "Optional",
            Help: "For the \"Start session\" button on devices. Placeholders: {uuid} (the ID of the computer in Splashtop), {mac} (001122AABBCC) and {macWithColons} (00:11:22:AA:BB:CC). Without it, devices only have a link to the web console."),
    ];

    private static bool OnPremMode(IntegrationConfig config) => string.Equals(config.Setting("deployment"), OnPrem, StringComparison.OrdinalIgnoreCase);

    public async Task<SourceFetchResult> FetchAsync(IntegrationConfig config, CancellationToken ct)
    {
        var integrationId = config.IntegrationIdOrKind();
        var csvPath = config.Setting("csvPath");
        var observedAt = csvPath is not null && File.Exists(csvPath)
            ? new DateTimeOffset(File.GetLastWriteTimeUtc(csvPath), TimeSpan.Zero)
            : DateTimeOffset.UtcNow;
        var truncated = false;
        var warnings = new List<string>();
        List<IReadOnlyDictionary<string, string?>> rows;
        if (csvPath is not null) rows = await ReadCsvAsync(csvPath, ct).ConfigureAwait(false);
        else if (OnPremMode(config)) (rows, truncated) = await ReadOnPremAsync(config, config.Flag("readInventory", true), warnings, ct).ConfigureAwait(false);
        else (rows, truncated) = await ReadApiAsync(config, MaxPages, ct).ConfigureAwait(false);
        var records = rows.Select(r => SplashtopMapper.Map(integrationId, r, observedAt)).OfType<SourceRecord>()
            .GroupBy(r => r.RecordId, StringComparer.Ordinal).Select(g => g.First()).ToList();
        // Rows without any usable computer mean the file or response has another layout (wrong delimiter, other column
        // names). Reported as an empty but complete list it would look like "all computers are gone".
        if (rows.Count > 0 && records.Count == 0)
            throw new SourceApiException(csvPath is not null
                ? $"Splashtop CSV: {rows.Count} rows but no computer could be read. Expected a comma, semicolon or tab separated export with an ID column (for example \"Client ID\")."
                : $"Splashtop: {rows.Count} items but none has a known ID property (client_id, uuid, id).");
        logger.LogInformation("Splashtop {Integration}: {Count} computers", config.Name, records.Count);
        foreach (var w in warnings) logger.LogWarning("Splashtop {Integration}: {Warning}", config.Name, w);
        if (!truncated) return new SourceFetchResult(records, true, warnings);
        if (OnPremMode(config) && csvPath is null)
        {
            warnings.Add($"The gateway returned {OnPremListLimit} computers, the most it lists at once: the list may be cut off, so no computer is removed in this run.");
            return new SourceFetchResult(records, false, warnings);
        }
        logger.LogWarning("Splashtop {Integration}: stopped after {Pages} pages; result marked incomplete", config.Name, MaxPages);
        return new SourceFetchResult(records, false, [.. warnings, $"Stopped after {MaxPages} pages of computers: the list is not complete."]);
    }

    public async Task<ConnectionTestResult> TestAsync(IntegrationConfig config, CancellationToken ct)
    {
        try
        {
            if (config.Setting("csvPath") is { } path)
            {
                return File.Exists(path) ? new ConnectionTestResult(true, "CSV file found.") : new ConnectionTestResult(false, "CSV file not found.");
            }
            if (OnPremMode(config))
            {
                var warnings = new List<string>();
                var inventory = config.Flag("readInventory", true);
                var probe = new List<JsonElement>();
                var (list, _) = await ReadOnPremAsync(config, inventory, warnings, ct, probe).ConfigureAwait(false);
                return new ConnectionTestResult(true, $"Connected to the Splashtop gateway: {list.Count} computers."
                    + (!inventory ? "" : warnings.Count > 0 ? " " + string.Join(" ", warnings) : list.Count == 0 ? "" : " " + SplashtopInventory.Describe(Math.Min(list.Count, ProbeSize), probe)));
            }
            var (rows, _) = await ReadApiAsync(config, 1, ct).ConfigureAwait(false);
            return new ConnectionTestResult(true, $"Connected to Splashtop, first page has {rows.Count} computers.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return new ConnectionTestResult(false, "Splashtop: " + SafeError.Describe(ex));
        }
    }

    internal static async Task<List<IReadOnlyDictionary<string, string?>>> ReadCsvAsync(string path, CancellationToken ct)
    {
        var rows = new List<IReadOnlyDictionary<string, string?>>();
        // Excel in German/French locales exports with semicolons; the delimiter is taken from the header line.
        char delimiter;
        using (var probe = new StreamReader(path))
            delimiter = Csv.DetectDelimiter(await probe.ReadLineAsync(ct).ConfigureAwait(false));
        using var reader = new StreamReader(path);
        await foreach (var row in Csv.ReadAsync(reader, ct, delimiter).ConfigureAwait(false))
        {
            rows.Add(row.ToDictionary(k => k.Key, k => (string?)k.Value, StringComparer.OrdinalIgnoreCase));
        }
        return rows;
    }

    /// <returns>The rows, and whether the page cap ended the list while the API still had more.</returns>
    private async Task<(List<IReadOnlyDictionary<string, string?>> Rows, bool Truncated)> ReadApiAsync(IntegrationConfig config, int maxPages, CancellationToken ct)
    {
        var http = httpFactory.CreateClient(SourceHttpClients.Splashtop);
        var baseUri = SettingsExtensions.BaseUri(config.Setting("baseUrl") ?? DefaultBaseUrl);
        var template = config.Setting("pathTemplate") ?? DefaultPathTemplate;
        var pageSize = Math.Clamp(config.Int("pageSize", DefaultPageSize), 1, 1000);
        var token = config.RequiredSecret("apiToken");
        if (template.Contains("{teamId}", StringComparison.Ordinal))
        {
            template = template.Replace("{teamId}", Uri.EscapeDataString(config.RequiredSetting("teamId")), StringComparison.Ordinal);
        }
        template = template.Replace("{pageSize}", pageSize.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        var paged = template.Contains("{page}", StringComparison.Ordinal);

        var rows = new List<IReadOnlyDictionary<string, string?>>();
        var seenRowHashes = new HashSet<string>(StringComparer.Ordinal);
        for (var page = 1; ; page++)
        {
            var path = template.Replace("{page}", page.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal).TrimStart('/');
            if (Uri.TryCreate(path, UriKind.Absolute, out _))
                throw new InvalidOperationException("Splashtop pathTemplate must be a relative path, not an absolute URL.");
            var requestUri = new Uri(baseUri, path);
            if (!string.Equals(requestUri.Host, baseUri.Host, StringComparison.OrdinalIgnoreCase) || requestUri.Scheme != Uri.UriSchemeHttps)
                throw new InvalidOperationException("Splashtop pathTemplate must stay on the configured HTTPS host.");
            using var res = await HttpSend.WithRetryAfterAsync(http, () =>
            {
                var req = new HttpRequestMessage(HttpMethod.Get, requestUri);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                return req;
            }, ct).ConfigureAwait(false);
            HttpSend.EnsureSuccess(res, "Splashtop computer list");
            var root = await HttpSend.ReadJsonAsync(res, "Splashtop computer list", ct).ConfigureAwait(false);
            var items = Items(root).ToList();
            var addedNew = 0;
            foreach (var item in items)
            {
                var flat = Flatten(item);
                rows.Add(flat);
                if (seenRowHashes.Add(item.GetRawText())) addedNew++;
            }
            if (!paged || items.Count < pageSize || addedNew == 0) break;
            if (page >= maxPages) return (rows, true);
        }
        return (rows, false);
    }

    /// <summary>
    /// On-Prem gateway: a token from <c>/api/oauth/v1/token</c> (client credentials, Basic authentication), the full list from
    /// <c>/api/open/v1/computers</c> (no paging) and, if wanted, serial, manufacturer, model and OS from
    /// <c>/api/open/v1/computers/inventory</c> in batches of 1'000 IDs. A failed inventory leaves the list as it is, with a warning.
    /// </summary>
    /// <param name="probe">For the connection test: only the first <see cref="ProbeSize"/> computers, whose inventory is added here.</param>
    /// <returns>The rows, and whether the list reached the gateway's maximum and may be cut off.</returns>
    private async Task<(List<IReadOnlyDictionary<string, string?>> Rows, bool Truncated)> ReadOnPremAsync(
        IntegrationConfig config, bool inventory, List<string> warnings, CancellationToken ct, List<JsonElement>? probe = null)
    {
        var http = httpFactory.CreateClient(SourceHttpClients.Splashtop);
        var baseUri = SettingsExtensions.BaseUri(config.RequiredSetting("gatewayUrl"));
        if (baseUri.Scheme != Uri.UriSchemeHttps) throw new InvalidOperationException("The Splashtop gateway URL must start with https://.");
        var token = await OnPremTokenAsync(http, baseUri, config.RequiredSetting("clientId"), config.RequiredSecret("clientSecret"), ct).ConfigureAwait(false);

        var root = await OnPremSendAsync(http, HttpMethod.Get, new Uri(baseUri, "api/open/v1/computers"), token, null, "Splashtop computer list", ct).ConfigureAwait(false);
        var items = Items(root).ToList();
        var rows = items.Select(Flatten).Select(r => (Dictionary<string, string?>)r).ToList();
        if (inventory && rows.Count > 0)
        {
            var byId = rows.Where(r => r.TryGetValue("id", out var id) && int.TryParse(id, out _))
                .GroupBy(r => int.Parse(r["id"]!, System.Globalization.CultureInfo.InvariantCulture)).ToDictionary(g => g.Key, g => g.First());
            var ids = byId.Keys.ToList();
            if (probe is not null) ids = ids.Take(ProbeSize).ToList();
            try
            {
                foreach (var batch in ids.Chunk(InventoryBatch))
                {
                    var body = JsonSerializer.Serialize(new { ids = batch, fields = new[] { "system", "hardware" } });
                    var inv = await OnPremSendAsync(http, HttpMethod.Post, new Uri(baseUri, "api/open/v1/computers/inventory"), token, body, "Splashtop inventory", ct).ConfigureAwait(false);
                    foreach (var item in Items(inv))
                    {
                        if (item.Long("id") is not { } id || id is < int.MinValue or > int.MaxValue || !byId.TryGetValue((int)id, out var row)) continue;
                        probe?.Add(item);
                        SplashtopMapper.PutInventory(row, SplashtopInventory.Read(item));
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                foreach (var row in rows) row.TryAdd(SplashtopMapper.DrivesKey, "");
                warnings.Add("The inventory could not be read (" + SafeError.Describe(ex) + "), so computers are read without serial numbers and hardware. Give the API client access to the inventory, or set \"Inventory\" to \"Do not read\".");
            }
        }
        return (rows.Cast<IReadOnlyDictionary<string, string?>>().ToList(), items.Count >= OnPremListLimit);
    }

    private static async Task<string> OnPremTokenAsync(HttpClient http, Uri baseUri, string clientId, string clientSecret, CancellationToken ct)
    {
        var basic = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(clientId + ":" + clientSecret));
        using var res = await HttpSend.WithRetryAfterAsync(http, () =>
        {
            var req = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUri, "api/oauth/v1/token"))
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["grant_type"] = "client_credentials" }),
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
            return req;
        }, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string? reason = null;
            try
            {
                var err = await HttpSend.ReadJsonAsync(res, "Splashtop token request", ct).ConfigureAwait(false);
                reason = err.Str("error_description") ?? err.Str("error");
            }
            catch (SourceApiException) { }
            throw new SourceApiException($"Splashtop token request failed with HTTP {(int)res.StatusCode}{(reason is null ? "" : ": " + reason)}. Check the API client ID and secret.", res.StatusCode);
        }
        var root = await HttpSend.ReadJsonAsync(res, "Splashtop token request", ct).ConfigureAwait(false);
        return root.Str("access_token") ?? throw new SourceApiException("Splashtop token response without access_token.");
    }

    /// <summary>Sends with the bearer token; the gateway's envelope carries <c>result</c> 40200 on success, else <c>errmsg</c>.</summary>
    private static async Task<JsonElement> OnPremSendAsync(HttpClient http, HttpMethod method, Uri uri, string token, string? jsonBody, string what, CancellationToken ct)
    {
        using var res = await HttpSend.WithRetryAfterAsync(http, () =>
        {
            var req = new HttpRequestMessage(method, uri);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (jsonBody is not null) req.Content = new StringContent(jsonBody, System.Text.Encoding.UTF8, "application/json");
            return req;
        }, ct).ConfigureAwait(false);
        HttpSend.EnsureSuccess(res, what);
        var root = await HttpSend.ReadJsonAsync(res, what, ct).ConfigureAwait(false);
        if (root.ValueKind == JsonValueKind.Object && root.Prop("result") is { ValueKind: JsonValueKind.Number } result
            && result.TryGetInt32(out var code) && code != 40200)
            throw new SourceApiException($"{what}: the gateway answered {code}" + (root.Str("errmsg") is { } msg ? $" ({msg})." : "."));
        return root;
    }

    /// <summary>Accepts a bare array or an envelope (<c>data</c>, <c>computers</c>, <c>items</c>, <c>results</c>, nested once).</summary>
    internal static IEnumerable<JsonElement> Items(JsonElement root) =>
        TryFindItems(root, 0, out var arr) ? arr.EnumerateArray() : [];

    private static bool TryFindItems(JsonElement root, int depth, out JsonElement array)
    {
        if (root.ValueKind == JsonValueKind.Array) { array = root; return true; }
        if (root.ValueKind == JsonValueKind.Object && depth <= 1)
        {
            foreach (var key in new[] { "data", "computers", "items", "results" })
            {
                if (root.Prop(key) is not { } v) continue;
                if (v.ValueKind == JsonValueKind.Array) { array = v; return true; }
                if (v.ValueKind == JsonValueKind.Object && TryFindItems(v, depth + 1, out array)) return true;
            }
        }
        array = default;
        return false;
    }

    internal static IReadOnlyDictionary<string, string?> Flatten(JsonElement e)
    {
        var d = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (e.ValueKind != JsonValueKind.Object) return d;
        foreach (var p in e.EnumerateObject())
        {
            d[p.Name] = p.Value.ValueKind switch
            {
                JsonValueKind.String => p.Value.GetString(),
                JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => p.Value.GetRawText(),
                JsonValueKind.Array => p.Value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()).ToList() is { Count: > 0 } list
                    ? string.Join(",", list) : null,
                _ => null,
            };
        }
        return d;
    }
}
