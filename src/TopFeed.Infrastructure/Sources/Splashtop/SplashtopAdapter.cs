using System.Net.Http.Headers;
using System.Text.Json;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Sources.Common;
using Microsoft.Extensions.Logging;

namespace TopFeed.Infrastructure.Sources.Splashtop;

/// <summary>
/// Splashtop computers via the Open API (plan-dependent, endpoint path configurable because the docs are unverified)
/// or, when <c>csvPath</c> is set, from a console CSV export.
/// </summary>
public sealed class SplashtopAdapter(IHttpClientFactory httpFactory, ILogger<SplashtopAdapter> logger) : ISourceAdapter
{
    public const string DefaultBaseUrl = "https://webapi.splashtop.com";
    public const string DefaultPathTemplate = "/api/open/v1/teams/{teamId}/computers?page={page}&per_page={pageSize}";
    public const int DefaultPageSize = 100;
    /// <summary>Upper bound of pages read in one run (guards against an endless list).</summary>
    internal int MaxPages { get; init; } = 10_000;

    public IntegrationType Type => IntegrationType.Splashtop;

    public IReadOnlyList<SettingDescriptor> Settings { get; } =
    [
        new("baseUrl", "API base URL", Required: false, Placeholder: DefaultBaseUrl),
        new("teamId", "Team ID", Required: false),
        new("pathTemplate", "Computer list path", Required: false, Placeholder: DefaultPathTemplate,
            Help: "Placeholders {teamId}, {page} (1-based), {pageSize}. Without {page} only one request is made."),
        new("pageSize", "Page size", Required: false, Placeholder: "100"),
        new("apiToken", "API token (read-only)", IsSecret: true, Required: false),
        new("csvPath", "CSV export file (fallback instead of API)", Required: false, Placeholder: "/data/splashtop/computers.csv"),
    ];

    public async Task<SourceFetchResult> FetchAsync(IntegrationConfig config, CancellationToken ct)
    {
        var integrationId = config.IntegrationIdOrKind();
        var csvPath = config.Setting("csvPath");
        var observedAt = csvPath is not null && File.Exists(csvPath)
            ? new DateTimeOffset(File.GetLastWriteTimeUtc(csvPath), TimeSpan.Zero)
            : DateTimeOffset.UtcNow;
        var truncated = false;
        List<IReadOnlyDictionary<string, string?>> rows;
        if (csvPath is not null) rows = await ReadCsvAsync(csvPath, ct).ConfigureAwait(false);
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
        if (!truncated) return SourceFetchResult.Complete(records);
        logger.LogWarning("Splashtop {Integration}: stopped after {Pages} pages; result marked incomplete", config.Name, MaxPages);
        return new SourceFetchResult(records, false, [$"Stopped after {MaxPages} pages of computers: the list is not complete."]);
    }

    public async Task<ConnectionTestResult> TestAsync(IntegrationConfig config, CancellationToken ct)
    {
        try
        {
            if (config.Setting("csvPath") is { } path)
            {
                return File.Exists(path) ? new ConnectionTestResult(true, "CSV file found.") : new ConnectionTestResult(false, "CSV file not found.");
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
                _ => null,
            };
        }
        return d;
    }
}
