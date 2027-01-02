using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TopFeed.Infrastructure.Integrations;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace TopFeed.Infrastructure.Topdesk;

/// <summary>Non-success response from TOPdesk. Never contains request headers or credentials.</summary>
public sealed class TopdeskApiException(HttpStatusCode status, string method, string path, string? responseExcerpt,
    IReadOnlyList<(string Field, string? Message)>? fieldErrors = null)
    : Exception($"TOPdesk {method} {path} failed with {(int)status} {status}." + (string.IsNullOrEmpty(responseExcerpt) ? "" : $" Response: {responseExcerpt}"))
{
    public HttpStatusCode StatusCode { get; } = status;
    public string? ResponseExcerpt { get; } = responseExcerpt;

    /// <summary>The fields TOPdesk refused, from a 400 response like <c>{"errors":[{"fieldName":"x","message":"..."}]}</c>.</summary>
    public IReadOnlyList<(string Field, string? Message)> FieldErrors()
    {
        if (StatusCode != HttpStatusCode.BadRequest) return [];
        // Parsed from the whole response when it was JSON: every error, whatever the order of its properties.
        if (fieldErrors is not null) return fieldErrors;
        if (string.IsNullOrEmpty(ResponseExcerpt)) return [];
        // Only the excerpt is known (it may be cut off): read the error objects one by one instead of parsing the
        // document. The properties of an object may come in any order.
        var result = new List<(string, string?)>();
        foreach (var obj in System.Text.RegularExpressions.Regex.Split(ResponseExcerpt, "\\}\\s*,\\s*\\{"))
        {
            var field = System.Text.RegularExpressions.Regex.Match(obj, "\"fieldName\"\\s*:\\s*\"(?<f>[^\"]+)\"");
            if (!field.Success) continue;
            var message = System.Text.RegularExpressions.Regex.Match(obj, "\"message\"\\s*:\\s*\"(?<m>[^\"]*)\"");
            result.Add((field.Groups["f"].Value, message.Success ? message.Groups["m"].Value : null));
        }
        return result;
    }

    /// <summary>The <c>errors</c> of a 400 response body (<c>fieldName</c> + <c>message</c>), or null when it is not such a document.</summary>
    internal static IReadOnlyList<(string Field, string? Message)>? ParseFieldErrors(string body)
    {
        try
        {
            var node = JsonNode.Parse(body);
            var errors = node as JsonArray ?? (node as JsonObject)?["errors"] as JsonArray;
            if (errors is null) return null;
            var result = new List<(string, string?)>();
            foreach (var e in errors.OfType<JsonObject>())
            {
                if (e["fieldName"] is JsonValue f && f.TryGetValue<string>(out var name) && name.Length > 0)
                    result.Add((name, e["message"] is JsonValue m && m.TryGetValue<string>(out var text) ? text : null));
            }
            return result;
        }
        catch (JsonException) { return null; }
    }
}

/// <summary>
/// Real TOPdesk client (Asset Management API under <c>/tas/api/assetmgmt</c>, incidents under <c>/tas/api/incidents</c>).
/// Settings: <c>baseUrl</c> (root URL, https), <c>username</c> (API operator), secret <c>applicationPassword</c>
/// (Basic auth), optional <c>requestsPerSecond</c> (5), <c>maxConcurrency</c> (4), <c>pageSize</c> (100),
/// <c>assetFields</c> (comma-separated field IDs to read; default: all fields of the template),
/// <c>statusFieldId</c> (field holding the asset status, handed over from the mapping; default TOPdesk's <c>@status</c>),
/// <c>archiveReasonId</c> (optional archiving reason).
/// Reading templates and assets, updating fields and creating assets have been used with a real TOPdesk. Request shapes
/// for which that is not known are isolated in methods marked "Unverified: confirm in M0 TOPdesk spike".
/// </summary>
public sealed class TopdeskClient : ITopdeskClient
{
    public const string HttpClientName = "TopFeed.Topdesk";
    private const string AssetApi = "tas/api/assetmgmt/";
    private const string IncidentApi = "tas/api/incidents";
    private const int MaxErrorExcerpt = 600;
    /// <summary>Longest incident request text TOPdesk gets, counted after HTML encoding.</summary>
    public const int MaxIncidentRequestLength = 20_000;
    /// <summary>Upper bound of pages per asset list (guards against a list that never ends).</summary>
    internal int MaxAssetPages { get; init; } = 100_000;

    private static readonly HashSet<string> MetaKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "id", "unid", "text", "archived", "templateId", "templateName", "type_id", "modificationDate", "@modificationDate",
        "@status", "@etag", "creationDate", "@creationDate", "metadata", "data", "settings", "fields",
    };

    private readonly HttpClient _http;
    private readonly TopdeskRequestThrottle _throttle;
    private readonly ILogger _logger;
    private readonly Uri _baseUri;
    private readonly AuthenticationHeaderValue _auth;
    private readonly int _pageSize;
    private readonly IReadOnlyList<string>? _assetFields;
    private readonly string _statusFieldId;
    private readonly SemaphoreSlim _statusOptionsLock = new(1, 1);
    private volatile IReadOnlyList<(string Id, string Name)>? _statusOptions;
    private readonly string? _archiveReasonId;
    private readonly SemaphoreSlim _templateLock = new(1, 1);
    private volatile IReadOnlyList<TopdeskTemplate>? _templates;

    public TopdeskClient(HttpClient http, IntegrationConfig config, TopdeskRequestThrottle throttle, ILogger<TopdeskClient>? logger = null)
    {
        _http = http;
        _throttle = throttle;
        _logger = logger ?? NullLogger<TopdeskClient>.Instance;
        _baseUri = NormalizeBaseUrl(config.RequiredSetting("baseUrl"));
        var user = config.RequiredSetting("username");
        var password = config.RequiredSecret("applicationPassword");
        _auth = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}")));
        _pageSize = int.TryParse(config.Setting("pageSize"), CultureInfo.InvariantCulture, out var ps) && ps > 0 ? ps : 100;
        _assetFields = config.Setting("assetFields")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        _statusFieldId = config.Setting(TopdeskStatusField.Setting) ?? "@status"; // from the mapping, see WithStatusField
        _archiveReasonId = config.Setting("archiveReasonId");
    }

    internal static Uri NormalizeBaseUrl(string baseUrl)
    {
        var s = baseUrl.Trim().TrimEnd('/');
        foreach (var suffix in new[] { "/tas/api", "/tas" })
            if (s.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) s = s[..^suffix.Length];
        if (!Uri.TryCreate(s + "/", UriKind.Absolute, out var uri)) throw new InvalidOperationException("TOPdesk baseUrl is not a valid absolute URL.");
        if (uri.Scheme != Uri.UriSchemeHttps) throw new InvalidOperationException("TOPdesk baseUrl must use https.");
        if (!string.IsNullOrEmpty(uri.UserInfo)) throw new InvalidOperationException("TOPdesk baseUrl must not contain credentials.");
        return uri;
    }

    // ------------------------------------------------------------------ connection test

    public async Task<ConnectionTestResult> TestAsync(CancellationToken ct)
    {
        try
        {
            var node = await SendAsync(HttpMethod.Get, AssetApi + "templates", null, ct).ConfigureAwait(false);
            var count = DataSet(node).Count;
            return new ConnectionTestResult(true, $"Connected to TOPdesk asset management, {count} templates visible.");
        }
        catch (TopdeskApiException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return new ConnectionTestResult(false, $"TOPdesk rejected the credentials ({(int)ex.StatusCode}). Check operator login, application password and its expiry, and the REST API / asset management permissions.");
        }
        catch (Exception ex) when ((ex is TopdeskApiException or HttpRequestException or TaskCanceledException or JsonException
            or Polly.Timeout.TimeoutRejectedException or Polly.CircuitBreaker.BrokenCircuitException)
            // A cancelled caller (shutdown, the user left the page) is not a failed connection test.
            && !(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            return new ConnectionTestResult(false, $"TOPdesk connection failed: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------ templates

    public async Task<IReadOnlyList<TopdeskTemplate>> GetTemplatesAsync(CancellationToken ct)
    {
        var node = await SendAsync(HttpMethod.Get, AssetApi + "templates", null, ct).ConfigureAwait(false);
        var result = new List<TopdeskTemplate>();
        foreach (var item in DataSet(node))
        {
            if (item is not JsonObject o) continue;
            var id = Str(o, "id");
            if (id is null) continue;
            var name = Str(o, "text") ?? Str(o, "name") ?? id;
            var fields = await GetTemplateFieldsAsync(id, ct).ConfigureAwait(false);
            result.Add(new TopdeskTemplate(id, name, fields));
        }
        _templates = result;
        return result;
    }

    /// <summary>
    /// Field definitions (ID, display name, type, dropdown options) of one template.
    /// <c>GET /assetmgmt/templates/{id}</c> returns the template with a <c>fields</c> collection (array or object keyed
    /// by field ID) whose dropdown fields carry <c>options</c> (<c>id</c> + <c>text</c>/<c>name</c>). If a tenant only
    /// exposes this via <c>GET /assetmgmt/assets/blank?templateId=</c> or a separate dropdown endpoint, change only this
    /// method and <see cref="ParseTemplateFields"/>.
    /// </summary>
    private async Task<IReadOnlyList<TopdeskTemplateField>> GetTemplateFieldsAsync(string templateId, CancellationToken ct)
    {
        var node = await SendAsync(HttpMethod.Get, AssetApi + "templates/" + Uri.EscapeDataString(templateId), null, ct).ConfigureAwait(false);
        return ParseTemplateFields(node);
    }

    internal static IReadOnlyList<TopdeskTemplateField> ParseTemplateFields(JsonNode? node)
    {
        var fieldsNode = node is JsonObject o ? (o["fields"] ?? (o["data"] as JsonObject)?["fields"]) : null;
        var entries = new List<(string? Key, JsonObject Field)>();
        switch (fieldsNode)
        {
            case JsonArray arr:
                entries.AddRange(arr.OfType<JsonObject>().Select(f => ((string?)null, f)));
                break;
            case JsonObject obj:
                entries.AddRange(obj.Where(kv => kv.Value is JsonObject).Select(kv => ((string?)kv.Key, (JsonObject)kv.Value!)));
                break;
        }

        var result = new List<TopdeskTemplateField>();
        foreach (var (key, f) in entries)
        {
            var id = Str(f, "id") ?? Str(f, "fieldId") ?? key;
            if (id is null) continue;
            var name = Str(f, "text") ?? Str(f, "displayName") ?? Str(f, "name") ?? id;
            var type = Str(f, "type") ?? Str(f, "fieldType") ?? Str(f, "dataType") ?? "";
            var options = new List<(string Id, string Name)>();
            if ((f["options"] ?? f["dropdownOptions"]) is JsonArray opts)
                foreach (var opt in opts.OfType<JsonObject>())
                    if (Str(opt, "id") is { } oid) options.Add((oid, Str(opt, "text") ?? Str(opt, "name") ?? oid));
            result.Add(new TopdeskTemplateField(id, name, type, options));
        }
        return result;
    }

    private async Task<IReadOnlyList<TopdeskTemplate>> CachedTemplatesAsync(CancellationToken ct)
    {
        if (_templates is { } t) return t;
        await _templateLock.WaitAsync(ct).ConfigureAwait(false);
        try { return _templates ?? await GetTemplatesAsync(ct).ConfigureAwait(false); }
        finally { _templateLock.Release(); }
    }

    // ------------------------------------------------------------------ assets: read

    public async IAsyncEnumerable<TopdeskAsset> GetAssetsAsync(IReadOnlyCollection<string> templateIds, DateTimeOffset? modifiedSince,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var templates = await CachedTemplatesAsync(ct).ConfigureAwait(false);
        await StatusOptionsAsync(ct).ConfigureAwait(false);
        foreach (var templateId in templateIds)
        {
            var template = templates.FirstOrDefault(t => t.Id == templateId);
            var fields = _assetFields ?? template?.Fields.Where(f => !IsGridType(f.Type)).Select(f => f.Id).ToList();
            // Offset paging over a changing set can return a row twice; dedupe per template.
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var fieldsChecked = false;
            foreach (var archived in new[] { false, true }) // archived assets are excluded from default lists
            {
                List<string>? previousPage = null;
                // The list ends with an empty page. A short page does not end it: TOPdesk may cap the page size below
                // the one asked for, and stopping there would pass off a part of the inventory as all of it.
                for (int pageStart = 0, pages = 1; ; pages++)
                {
                    JsonNode? node;
                    try
                    {
                        node = await SendAsync(HttpMethod.Get, BuildAssetListQuery(templateId, archived, fields, modifiedSince, pageStart, _pageSize, _statusFieldId), null, ct).ConfigureAwait(false);
                    }
                    catch (TopdeskApiException ex) when (ex.StatusCode == HttpStatusCode.BadRequest && !fieldsChecked && fields is { Count: > 0 })
                    {
                        // One field TOPdesk does not know in the list makes it refuse the whole request. Find out which.
                        fieldsChecked = true;
                        var accepted = await AcceptedListFieldsAsync(templateId, fields, ct).ConfigureAwait(false);
                        if (accepted.Count == 0 || accepted.Count == fields.Count) throw; // not caused by single fields
                        _logger.LogWarning("TOPdesk refused the field(s) {Fields} in the asset list of template {Template}; they are read as empty. Correct assetFields or the template.",
                            string.Join(", ", fields.Except(accepted, StringComparer.OrdinalIgnoreCase)), template?.Name ?? templateId);
                        fields = accepted;
                        node = await SendAsync(HttpMethod.Get, BuildAssetListQuery(templateId, archived, fields, modifiedSince, pageStart, _pageSize, _statusFieldId), null, ct).ConfigureAwait(false);
                    }
                    var items = DataSet(node);
                    if (items.Count == 0) break;
                    var page = new List<string>(items.Count);
                    foreach (var item in items.OfType<JsonObject>())
                    {
                        var asset = ParseAsset(item, templateId, template?.Name, archived, fields);
                        if (asset is null) continue;
                        page.Add(asset.Id);
                        if (seen.Add(asset.Id)) yield return asset;
                    }
                    if (previousPage is not null && page.Count > 0 && page.SequenceEqual(previousPage, StringComparer.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"TOPdesk returned the same page of assets twice for template '{template?.Name ?? templateId}' (pageStart {pageStart} was not honoured). The asset list would be incomplete, so reading it was aborted.");
                    if (pages >= MaxAssetPages)
                        throw new InvalidOperationException($"The asset list of template '{template?.Name ?? templateId}' did not end after {MaxAssetPages} pages. Reading it was aborted.");
                    previousPage = page;
                    pageStart += items.Count;
                }
            }
        }
    }

    /// <summary>
    /// Asset-IDs containing a text, over all templates (for a counter in an Asset-ID pattern). Assumed: the asset list
    /// takes <c>nameFragment</c> without <c>templateId</c>; unverified against a live TOPdesk.
    /// </summary>
    public async Task<IReadOnlyList<string>> GetAssetNamesAsync(string fragment, CancellationToken ct)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var archived in new[] { false, true })
        {
            for (int pageStart = 0, pages = 1; ; pages++)
            {
                var q = new List<string>
                {
                    "archived=" + (archived ? "true" : "false"),
                    "fields=name",
                    "pageStart=" + pageStart.ToString(CultureInfo.InvariantCulture),
                    "pageSize=" + _pageSize.ToString(CultureInfo.InvariantCulture),
                };
                if (fragment.Length > 0) q.Insert(0, "nameFragment=" + Uri.EscapeDataString(fragment));
                var items = DataSet(await SendAsync(HttpMethod.Get, AssetApi + "assets?" + string.Join('&', q), null, ct).ConfigureAwait(false));
                if (items.Count == 0) break;
                var added = 0;
                foreach (var item in items.OfType<JsonObject>())
                    if ((item["name"] as JsonValue)?.TryGetValue<string>(out var name) == true && names.Add(name)) added++;
                if (added == 0 || pages >= MaxAssetPages) break;   // a page with nothing new: pageStart not honoured
                pageStart += items.Count;
            }
        }
        return names.ToList();
    }

    /// <summary>The fields of <paramref name="fields"/> that TOPdesk accepts in the asset list, each tried on its own.</summary>
    private async Task<IReadOnlyList<string>> AcceptedListFieldsAsync(string templateId, IReadOnlyList<string> fields, CancellationToken ct)
    {
        var accepted = new List<string>();
        foreach (var field in fields)
        {
            try
            {
                await SendAsync(HttpMethod.Get, BuildAssetListQuery(templateId, false, [field], null, 0, 1, _statusFieldId), null, ct).ConfigureAwait(false);
                accepted.Add(field);
            }
            catch (TopdeskApiException ex) when (ex.StatusCode == HttpStatusCode.BadRequest) { }
        }
        return accepted;
    }

    /// <summary>
    /// Query string for the asset list: <c>templateId</c>, <c>archived</c> (true = only archived), <c>fields</c>
    /// (comma-separated field IDs), <c>pageStart</c>/<c>pageSize</c> (offset paging).
    /// Unverified: confirm in M0 TOPdesk spike. Assumed: <c>$filter=modificationDate gt '...'</c> for the delta read.
    /// </summary>
    internal static string BuildAssetListQuery(string templateId, bool archived, IReadOnlyList<string>? fields,
        DateTimeOffset? modifiedSince, int pageStart, int pageSize, string statusFieldId = "@status")
    {
        var q = new List<string>
        {
            "templateId=" + Uri.EscapeDataString(templateId),
            "archived=" + (archived ? "true" : "false"),
            "pageStart=" + pageStart.ToString(CultureInfo.InvariantCulture),
            "pageSize=" + pageSize.ToString(CultureInfo.InvariantCulture),
        };
        if (fields is { Count: > 0 })
        {
            var all = new[] { "name", "archived" }.Concat(fields).Concat([statusFieldId, "modificationDate"])
                .Where(f => !string.IsNullOrWhiteSpace(f)).Distinct(StringComparer.OrdinalIgnoreCase);
            q.Add("fields=" + Uri.EscapeDataString(string.Join(',', all)));
        }
        if (modifiedSince is { } since)
            q.Add("$filter=" + Uri.EscapeDataString($"modificationDate gt '{since.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}'"));
        return AssetApi + "assets?" + string.Join('&', q);
    }

    public async Task<TopdeskAsset?> GetAssetAsync(string id, CancellationToken ct)
    {
        var node = await SendAsync(HttpMethod.Get, AssetApi + "assets/" + Uri.EscapeDataString(id), null, ct, allowNotFound: true).ConfigureAwait(false);
        if (node is not JsonObject o) return null;
        await StatusOptionsAsync(ct).ConfigureAwait(false);
        var asset = ParseAsset(o, null, null, false);
        if (asset is null) return null;
        if (asset.Id.Length == 0) asset = asset with { Id = id };
        if (asset.TemplateName is null && _templates?.FirstOrDefault(t => t.Id == asset.TemplateId) is { } tpl)
            asset = asset with { TemplateName = tpl.Name };
        return asset;
    }

    /// <summary>
    /// Maps a list item or a single-asset response to <see cref="TopdeskAsset"/>.
    /// List items are flat objects (<c>id</c>, <c>text</c>/<c>name</c>,
    /// <c>archived</c>, field IDs as properties); the single GET wraps values in <c>data</c> and template info in
    /// <c>metadata</c>. Dropdown values are objects; fields keep their option <c>id</c> because mappings use option IDs,
    /// the status keeps the option name (see <see cref="StatusOf"/>). A field of <paramref name="asked"/> without a value in
    /// the answer is an empty one. A field TOPdesk refused in the list is not in <paramref name="asked"/> and stays missing.
    /// </summary>
    internal TopdeskAsset? ParseAsset(JsonObject item, string? templateId, string? templateName, bool archivedDefault, IReadOnlyList<string>? asked = null)
    {
        var data = item["data"] as JsonObject ?? item;
        var meta = item["metadata"] as JsonObject;
        var id = Str(item, "id") ?? Str(data, "id") ?? Str(data, "unid") ?? Str(meta, "id") ?? "";
        if (id.Length == 0 && templateId is not null) return null;

        var fields = new Dictionary<string, string?>(StringComparer.Ordinal);
        var options = new Dictionary<string, (string Id, string Name)>(StringComparer.Ordinal);
        foreach (var (key, value) in data)
        {
            // Metadata is not a field. A status field the administrator configured (statusFieldId) is a real field and stays.
            if (MetaKeys.Contains(key)) continue;
            fields[key] = FieldValueToString(value);
            // A dropdown value is an object with the option ID and its name: remember both, to translate values later.
            if (value is JsonObject o && Str(o, "id") is { } oid && (Str(o, "name") ?? Str(o, "text")) is { } oname) options[key] = (oid, oname);
        }

        foreach (var field in asked ?? [])
            if (!MetaKeys.Contains(field)) fields.TryAdd(field, null);

        var name = Str(data, "name") ?? Str(item, "text") ?? Str(data, "text") ?? id;
        fields.Remove("name");
        var archived = Bool(data, "archived") ?? Bool(meta, "archived") ?? Bool(item, "archived") ?? archivedDefault;
        var tplId = Str(meta, "templateId") ?? Str(data, "templateId") ?? Str(data, "type_id") ?? templateId ?? "";
        var tplName = Str(meta, "templateName") ?? Str(data, "templateName") ?? templateName;
        var (status, statusOptionId) = data.TryGetPropertyValue(_statusFieldId, out var statusNode) ? StatusOf(statusNode) : (null, null);
        var modified = Date(meta, "modificationDate") ?? Date(data, "modificationDate") ?? Date(data, "@modificationDate");
        return new TopdeskAsset(id, name, tplId, tplName, status, archived, fields, modified) { Options = options, StatusOptionId = statusOptionId };
    }

    /// <summary>
    /// The status as text: for a dropdown its option name, so the status lists on the Rules page hold the names people
    /// see in TOPdesk, not option IDs. A bare option ID is translated with the options of the status field.
    /// </summary>
    private (string? Status, string? OptionId) StatusOf(JsonNode? value)
    {
        if (value is JsonObject o && Str(o, "id") is { } oid)
            return (Str(o, "name") ?? Str(o, "text") ?? OptionName(oid) ?? oid, oid);
        var text = FieldValueToString(value);
        return text is not null && OptionName(text) is { } name ? (name, text) : (text, null);
    }

    private string? OptionName(string optionId) =>
        _statusOptions?.FirstOrDefault(x => string.Equals(x.Id, optionId, StringComparison.OrdinalIgnoreCase)) is { Id: not null } hit ? hit.Name : null;

    /// <summary>
    /// The options of the status field when it is a dropdown, read once per client: from TOPdesk's dropdown list and the
    /// template definitions. Empty for TOPdesk's own <c>@status</c> and for a field that is no dropdown.
    /// </summary>
    private async Task<IReadOnlyList<(string Id, string Name)>> StatusOptionsAsync(CancellationToken ct)
    {
        if (_statusOptions is { } known) return known;
        if (_statusFieldId.StartsWith('@')) return _statusOptions = [];
        await _statusOptionsLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_statusOptions is { } again) return again;
            var list = new List<(string Id, string Name)>();
            try { list.AddRange(await GetDropdownOptionsAsync(_statusFieldId, ct).ConfigureAwait(false) ?? []); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogWarning("The options of the status field {Field} could not be read from TOPdesk: {Error}", _statusFieldId, ex.Message);
            }
            try
            {
                foreach (var f in (await CachedTemplatesAsync(ct).ConfigureAwait(false)).SelectMany(t => t.Fields).Where(f => f.Id == _statusFieldId))
                    foreach (var opt in f.Options)
                        if (!list.Any(x => string.Equals(x.Id, opt.Id, StringComparison.OrdinalIgnoreCase))) list.Add(opt);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "Templates not read for the options of the status field");
            }
            return _statusOptions = list;
        }
        finally { _statusOptionsLock.Release(); }
    }

    /// <summary>
    /// What to write into the status field for a status name: for a dropdown the ID of the option with that name (case
    /// ignored), or the value itself when it already is an option ID. A name the dropdown does not offer is refused.
    /// </summary>
    internal async Task<string> StatusValueAsync(string status, CancellationToken ct)
    {
        var options = await StatusOptionsAsync(ct).ConfigureAwait(false);
        if (options.Count == 0) return status;
        var wanted = status.Trim();
        foreach (var (id, name) in options)
            if (string.Equals(name.Trim(), wanted, StringComparison.OrdinalIgnoreCase)) return id;
        foreach (var (id, _) in options)
            if (string.Equals(id, wanted, StringComparison.OrdinalIgnoreCase)) return id;
        throw new InvalidOperationException(
            $"The status field {_statusFieldId} in TOPdesk has no option \"{wanted}\". Add it there, or choose another status on the Rules page.");
    }

    internal static string? FieldValueToString(JsonNode? value) => value switch
    {
        null => null,
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonValue v when v.TryGetValue<bool>(out var b) => b ? "true" : "false",
        JsonValue v => v.ToJsonString(),
        JsonObject o => Str(o, "id") ?? Str(o, "name") ?? Str(o, "text") ?? o.ToJsonString(),
        _ => value.ToJsonString(),
    };

    /// <summary>
    /// The options of a dropdown field: <c>GET /dropdowns/{fieldId}?field=name</c>. TOPdesk answers 404 or 400 for a
    /// field that is no dropdown (or one whose options come from elsewhere, such as persons); that gives null.
    /// </summary>
    public async Task<IReadOnlyList<(string Id, string Name)>?> GetDropdownOptionsAsync(string fieldId, CancellationToken ct)
    {
        JsonNode? node;
        try
        {
            node = await SendAsync(HttpMethod.Get, AssetApi + "dropdowns/" + Uri.EscapeDataString(fieldId) + "?field=name", null, ct, allowNotFound: true).ConfigureAwait(false);
        }
        catch (TopdeskApiException ex) when (ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.MethodNotAllowed or HttpStatusCode.UnprocessableEntity)
        {
            return null;
        }
        if ((node as JsonObject)?["results"] is not JsonArray results) return null;
        return results.OfType<JsonObject>().Select(o => (Id: Str(o, "id"), Name: Str(o, "name") ?? Str(o, "text")))
            .Where(o => o.Id is not null).Select(o => (o.Id!, o.Name ?? o.Id!)).ToList();
    }

    /// <summary>
    /// <c>GET /fields/{id}</c> in the v2 form (<c>application/x.topdesk-am-fields-v2+json</c>): <c>properties.maxLength</c>
    /// of a text field. Asked once per field and client. Null when TOPdesk does not answer it (older version, no
    /// permission, a field of another type). Unverified for the built-in "name" field.
    /// </summary>
    public async Task<int?> GetTextFieldMaxLengthAsync(string fieldId, CancellationToken ct)
    {
        if (_maxLengths.TryGetValue(fieldId, out var known)) return known;
        int? max = null;
        try
        {
            var node = await SendAsync(HttpMethod.Get, AssetApi + "fields/" + Uri.EscapeDataString(fieldId), null, ct, allowNotFound: true,
                accept: "application/x.topdesk-am-fields-v2+json").ConfigureAwait(false) as JsonObject;
            if ((node?["properties"] as JsonObject)?["maxLength"] is JsonValue v && v.TryGetValue<int>(out var m) && m > 0) max = m;
        }
        catch (TopdeskApiException ex) when (ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden or HttpStatusCode.MethodNotAllowed
                                                 or HttpStatusCode.NotAcceptable or HttpStatusCode.UnsupportedMediaType or HttpStatusCode.UnprocessableEntity)
        {
        }
        _maxLengths[fieldId] = max;
        return max;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int?> _maxLengths = new(StringComparer.OrdinalIgnoreCase);

    // ------------------------------------------------------------------ assets: write

    public async Task UpdateAssetAsync(string id, IReadOnlyDictionary<string, string?> fields, CancellationToken ct)
    {
        if (fields.Count == 0) return;
        var isBoolean = await BooleanFieldsAsync(fields.Values, null, ct).ConfigureAwait(false);
        await SendAsync(HttpMethod.Post, AssetApi + "assets/" + Uri.EscapeDataString(id), BuildFieldPayload(fields, isBoolean), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Tells whether a field is a boolean one, from the template definitions: true, false, or null when no template
    /// (of <paramref name="templateId"/>, or any when null) defines the field. The templates are only loaded when a
    /// value is the word true or false, because only then the answer matters.
    /// </summary>
    private async Task<Func<string, bool?>?> BooleanFieldsAsync(IEnumerable<string?> values, string? templateId, CancellationToken ct)
    {
        if (!values.Any(v => v is "true" or "false")) return null;
        var templates = await CachedTemplatesAsync(ct).ConfigureAwait(false);
        return fieldId =>
        {
            var types = templates.Where(t => templateId is null || t.Id == templateId)
                .SelectMany(t => t.Fields).Where(f => f.Id == fieldId && f.Type.Length > 0).Select(f => IsBooleanType(f.Type)).ToList();
            // A field without a type in the template counts as not defined: the old coercion applies.
            return types.Count == 0 ? null : types.All(b => b);
        };
    }

    private static bool IsBooleanType(string type) =>
        type.Contains("bool", StringComparison.OrdinalIgnoreCase) || type.Contains("checkbox", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Partial-update / create body: field IDs as keys. Values are sent as strings, null clears the field. The words
    /// "true"/"false" become JSON booleans for boolean fields; in a field the template defines with another type (a
    /// text field holding the word "true") they stay text. Without a definition of the field (<paramref name="isBoolean"/>
    /// null or answering null) they are sent as booleans, as before. Dropdown values must already be option IDs.
    /// Unverified: confirm in M0 TOPdesk spike whether number and date fields accept string values or need typed JSON.
    /// </summary>
    internal static JsonObject BuildFieldPayload(IReadOnlyDictionary<string, string?> fields, Func<string, bool?>? isBoolean = null)
    {
        var body = new JsonObject();
        foreach (var (key, value) in fields)
        {
            body[key] = value switch
            {
                null => null,
                "true" or "false" when isBoolean?.Invoke(key) ?? true => JsonValue.Create(value == "true"),
                _ => JsonValue.Create(value),
            };
        }
        return body;
    }

    /// <summary>
    /// Creates an asset. When the template numbers its assets itself (automatic numbering), the name is left out and
    /// TOPdesk gives the next number, as for an asset created by hand; <paramref name="name"/> is used only otherwise.
    /// </summary>
    public async Task<string> CreateAssetAsync(string templateId, string name, IReadOnlyDictionary<string, string?> fields, CancellationToken ct, bool keepName = false)
    {
        var isBoolean = await BooleanFieldsAsync(fields.Values, templateId, ct).ConfigureAwait(false);
        var numbered = !keepName && await NumbersAssetsAsync(templateId, ct).ConfigureAwait(false);
        JsonNode? node;
        try { node = await SendAsync(HttpMethod.Post, AssetApi + "assets", BuildCreatePayload(templateId, numbered ? null : name, fields, isBoolean), ct).ConfigureAwait(false); }
        catch (TopdeskApiException ex) when (numbered && ex.FieldErrors().Any(e => string.Equals(e.Field, "name", StringComparison.OrdinalIgnoreCase)))
        {
            // The template said it numbers its assets, but TOPdesk wants an Asset-ID after all ("field cannot be empty"):
            // send the name, now and for the rest of this client's life.
            _numbering[templateId] = false;
            _logger.LogWarning("TOPdesk asks for an Asset-ID on template {Template} although the template reports automatic numbering; TopFeed sends the name.", templateId);
            node = await SendAsync(HttpMethod.Post, AssetApi + "assets", BuildCreatePayload(templateId, name, fields, isBoolean), ct).ConfigureAwait(false);
        }
        var o = node as JsonObject;
        return Str(o, "id") ?? Str(o?["data"] as JsonObject, "id") ?? Str(o?["data"] as JsonObject, "unid")
            ?? throw new InvalidOperationException("TOPdesk did not return the ID of the created asset.");
    }

    /// <summary><c>POST /assets</c> with <c>type_id</c> = template ID.</summary>
    internal static JsonObject BuildCreatePayload(string templateId, string? name, IReadOnlyDictionary<string, string?> fields, Func<string, bool?>? isBoolean = null)
    {
        var body = BuildFieldPayload(fields, isBoolean);
        body["type_id"] = templateId;
        // TOPdesk: the name is a non-empty text or left out; left out, the template's automatic numbering names the asset.
        // A value mapped to the name field itself stays.
        if (!string.IsNullOrWhiteSpace(name)) body["name"] = name;
        else if (body["name"] is null) body.Remove("name");
        return body;
    }

    /// <summary>
    /// Whether the template numbers its assets itself: <c>metadata.autoNumbering.enabled</c> of the blank asset card
    /// (<c>GET /assets/blank?templateId=</c>). Asked once per template and client; when TOPdesk does not say, false
    /// (the name is sent, as before).
    /// </summary>
    public async Task<bool> NumbersAssetsAsync(string templateId, CancellationToken ct)
    {
        if (_numbering.TryGetValue(templateId, out var known)) return known;
        var numbered = false;
        try
        {
            var node = await SendAsync(HttpMethod.Get, AssetApi + "assets/blank?templateId=" + Uri.EscapeDataString(templateId), null, ct, allowNotFound: true).ConfigureAwait(false);
            numbered = ((node as JsonObject)?["metadata"] as JsonObject)?["autoNumbering"] is JsonObject auto && Bool(auto, "enabled") == true;
        }
        catch (TopdeskApiException ex) when (ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden or HttpStatusCode.MethodNotAllowed)
        {
        }
        _numbering[templateId] = numbered;
        return numbered;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _numbering = new(StringComparer.Ordinal);

    /// <summary>
    /// Status change. "archived" archives the asset, any other status unarchives it if needed and writes the status field
    /// (<c>statusFieldId</c>; for a dropdown the ID of the option with that name, see <see cref="StatusValueAsync"/>).
    /// <c>POST /assets/{id}/archive</c> is refused without a <c>reasonId</c>. Unverified: confirm in M0 TOPdesk spike that
    /// it archives with one, and <c>POST /assets/{id}/unarchive</c>.
    /// </summary>
    public async Task SetStatusAsync(string id, string status, CancellationToken ct)
    {
        var path = AssetApi + "assets/" + Uri.EscapeDataString(id);
        if (string.Equals(status, "archived", StringComparison.OrdinalIgnoreCase))
        {
            await ArchiveAssetAsync(id, null, ct).ConfigureAwait(false);
            return;
        }
        // A name the dropdown does not offer is refused before anything changes, also the unarchiving.
        var value = string.IsNullOrWhiteSpace(status) ? null : await StatusValueAsync(status, ct).ConfigureAwait(false);
        var current = await GetAssetAsync(id, ct).ConfigureAwait(false) ?? throw new TopdeskApiException(HttpStatusCode.NotFound, "GET", "assets/{id}", null);
        if (current.Archived) await SendAsync(HttpMethod.Post, path + "/unarchive", new JsonObject(), ct).ConfigureAwait(false);
        if (value is null) return;
        await SendAsync(HttpMethod.Post, path, BuildFieldPayload(new Dictionary<string, string?> { [_statusFieldId] = value }), ct).ConfigureAwait(false);
    }

    public async Task ArchiveAssetAsync(string id, string? reasonId, CancellationToken ct)
    {
        var reason = string.IsNullOrWhiteSpace(reasonId) ? _archiveReasonId : reasonId.Trim();
        var body = string.IsNullOrWhiteSpace(reason) ? new JsonObject() : new JsonObject { ["reasonId"] = reason };
        try
        {
            await SendAsync(HttpMethod.Post, AssetApi + "assets/" + Uri.EscapeDataString(id) + "/archive", body, ct).ConfigureAwait(false);
        }
        catch (TopdeskApiException ex) when (ex.StatusCode == HttpStatusCode.BadRequest && string.IsNullOrWhiteSpace(reason)
                                             && ex.Message.Contains("reasonId", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("TOPdesk archives an asset only with an archiving reason. Choose one under Software catalog, Names and settings, \"Archiving reason\".", ex);
        }
    }

    public async Task<IReadOnlyList<(string Id, string Name)>> GetArchivingReasonsAsync(CancellationToken ct)
    {
        var node = await SendAsync(HttpMethod.Get, "tas/api/archiving-reasons", null, ct).ConfigureAwait(false);
        return DataSet(node).OfType<JsonObject>()
            .Select(o => (Id: Str(o, "id") ?? "", Name: Str(o, "name") ?? Str(o, "id") ?? ""))
            .Where(r => r.Id.Length > 0).OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task DeleteAssetAsync(string id, CancellationToken ct)
    {
        // TOPdesk deletes several assets in one call and answers which it kept; asking for the asset afterwards is the
        // one answer that does not depend on how that list is written.
        await SendAsync(HttpMethod.Post, AssetApi + "assets/delete", new JsonObject { ["unids"] = new JsonArray(id) }, ct).ConfigureAwait(false);
        if (await GetAssetAsync(id, ct).ConfigureAwait(false) is not null)
            throw new InvalidOperationException("TOPdesk did not delete the asset. An asset that other assets, incidents or changes refer to cannot be deleted; archive it instead.");
    }

    /// <summary>
    /// Makes the rows of a data grid on an asset the given rows. In TOPdesk each row is an asset of its own (template:
    /// <c>properties.templateId</c> of the grid field), and the host asset lists the IDs of its rows in the field
    /// <c>@gridwidgetfield_{widget}</c>. Rows that are already there with the same values are kept. A row with the same
    /// <paramref name="rowKey"/> values but other values elsewhere is updated in place (<c>POST /assets/gridFieldAsset</c>);
    /// should TOPdesk refuse that, it is replaced instead. Rows no longer wanted are deleted
    /// (<c>POST /assets/deleteGridFieldAsset</c>), also those the grid shows although the host does not list them, the new ones
    /// are created (<c>POST /assets</c> with <c>type_id</c>), and the host gets the new list of row IDs with its <c>@etag</c>,
    /// as the TOPdesk card does it.
    /// Row keys are matched to the grid's columns by field ID, else by display name (TOPdesk names a column "name"
    /// <c>name-1</c>); values are cut to the column's maximum length.
    /// </summary>
    /// <param name="rowKey">Keys that tell the rows apart (a MAC address and source, say); null or empty: a changed row is replaced.</param>
    /// <summary>
    /// Whether a grid column (its ID or display name) stands for one of TopFeed's keys, ignoring case, spaces, dashes,
    /// underscores and a plural "s": "DNS server", "dns-servers" and "DNS_Servers" all stand for <c>dns_servers</c>.
    /// </summary>
    public static bool SameColumn(string? column, string key) =>
        column is not null && ColumnKey(column) is { Length: > 0 } c && c == ColumnKey(key);

    private static string ColumnKey(string s)
    {
        var letters = new string(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        return letters.Length > 2 && letters.EndsWith('s') ? letters[..^1] : letters;
    }

    public async Task<IReadOnlyList<(string Id, string? Name)>?> GetGridColumnsAsync(string assetId, string gridFieldId, CancellationToken ct)
    {
        var host = await SendAsync(HttpMethod.Get, AssetApi + "assets/" + Uri.EscapeDataString(assetId), null, ct, allowNotFound: true).ConfigureAwait(false) as JsonObject;
        if (host is null || FindGrid(host, gridFieldId) is not { } grid) return null;
        var values = await SendAsync(HttpMethod.Get, AssetApi + "assets/getGridFieldValues?assetId=" + Uri.EscapeDataString(assetId)
            + "&fieldId=" + Uri.EscapeDataString(grid.FieldId), null, ct).ConfigureAwait(false) as JsonObject;
        if (values?["columns"] is not JsonArray cols) return null;
        return cols.OfType<JsonObject>().Where(c => Str(c, "fieldName") is not null).Select(c => (Str(c, "fieldName")!, Str(c, "displayName"))).ToList();
    }

    public async Task<GridChange> SetGridAsync(string assetId, string gridFieldId, IReadOnlyList<IReadOnlyDictionary<string, string?>> rows,
        IReadOnlyList<string>? rowKey, CancellationToken ct)
    {
        var hostPath = AssetApi + "assets/" + Uri.EscapeDataString(assetId);
        var host = await SendAsync(HttpMethod.Get, hostPath, null, ct).ConfigureAwait(false) as JsonObject
                   ?? throw new TopdeskApiException(HttpStatusCode.NotFound, "GET", "assets/{id}", null);
        var grid = FindGrid(host, gridFieldId)
                   ?? throw new InvalidOperationException($"The asset has no data grid '{gridFieldId}'. Choose the grid on the TOPdesk mapping page again (Reload fields from TOPdesk).");
        var etag = Str(host["data"] as JsonObject, "@etag");

        var (columns, existing) = await ReadGridAsync(assetId, grid.FieldId, ct).ConfigureAwait(false);
        var current = ListIds(host, grid.FieldId);
        // A row the grid shows but the host does not list, such as an interrupted write can leave behind, is stuck. Last, so
        // that a listed row with the same values is the one that stays.
        var listed = current.ToHashSet(StringComparer.OrdinalIgnoreCase);
        existing = existing.OrderBy(e => !listed.Contains(Str(e, "unid")!)).ToList();
        // Our keys → the grid's columns.
        var wanted = rows.Select(r => ToColumns(r, columns)).ToList();
        if (columns.Count > 0 && rows.Count > 0 && wanted.All(w => w.Count == 0))
            throw new InvalidOperationException($"The grid '{grid.Name}' has none of the columns {string.Join(", ", rows[0].Keys)}. Give its columns these IDs or names.");
        var keyColumns = (rowKey ?? []).Select(k => FindColumn(columns, k).Id).OfType<string>().Distinct().ToList();
        var change = Change(rows, rowKey ?? [], columns, existing, wanted);

        // A row that is there with the same values is kept; each existing row serves one wanted row at most.
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var final = new List<string?>();
        var unmatched = new List<int>();
        for (var i = 0; i < wanted.Count; i++)
        {
            var w = wanted[i];
            var same = existing.FirstOrDefault(e => !used.Contains(Str(e, "unid")!) && w.All(kv => Norm(Str(e, kv.Key)) == Norm(kv.Value)));
            if (same is not null) { used.Add(Str(same, "unid")!); final.Add(Str(same, "unid")); }
            else { final.Add(null); unmatched.Add(i); }
        }

        // A row with the same key (MAC address and source, say) is updated in place: one request instead of three.
        var toCreate = new List<int>();
        var updated = false;
        foreach (var i in unmatched)
        {
            var w = wanted[i];
            var match = keyColumns.Count == 0 || keyColumns.Any(k => Norm(w.GetValueOrDefault(k)).Length == 0) ? null
                : existing.FirstOrDefault(e => !used.Contains(Str(e, "unid")!)
                                               && keyColumns.All(k => string.Equals(Norm(Str(e, k)), Norm(w.GetValueOrDefault(k)), StringComparison.OrdinalIgnoreCase)));
            if (match is null) { toCreate.Add(i); continue; }
            var rowId = Str(match, "unid")!;
            var body = BuildFieldPayload(w.Where(kv => Norm(Str(match, kv.Key)) != Norm(kv.Value)).ToDictionary(kv => kv.Key, kv => kv.Value));
            if (Str(match, "@etag") is { } rowEtag) body["@etag"] = rowEtag;
            try
            {
                await SendAsync(HttpMethod.Post, AssetApi + "assets/gridFieldAsset?assetId=" + Uri.EscapeDataString(rowId)
                    + "&hostAssetId=" + Uri.EscapeDataString(assetId), body, ct).ConfigureAwait(false);
            }
            catch (TopdeskApiException ex) when (ex.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests))
            {
                // Replace the row instead: the old one is deleted below, a new one created.
                _logger.LogWarning("TOPdesk refused to update row {Row} of grid {Grid} ({Status}); the row is replaced instead.", rowId, grid.Name, (int)ex.StatusCode);
                toCreate.Add(i);
                continue;
            }
            used.Add(rowId);
            final[i] = rowId;
            updated = true;
        }

        var stuck = existing.Where(e => Str(e, "unid") is { } id && !listed.Contains(id) && !used.Contains(id)).ToList();
        var hostChanges = toCreate.Count > 0 || stuck.Count > 0 || current.Any(id => !used.Contains(id)) || !final.SequenceEqual(current);
        if (updated && hostChanges)
        {
            // An updated row may have changed the host's etag: read it again before the host is written.
            var again = await SendAsync(HttpMethod.Get, hostPath, null, ct).ConfigureAwait(false) as JsonObject;
            etag = Str(again?["data"] as JsonObject, "@etag") ?? etag;
        }

        // Rows no longer wanted. Each delete updates the host and returns its new etag.
        var remaining = current.ToList();
        foreach (var gone in current.Where(id => !used.Contains(id)))
        {
            remaining.Remove(gone);
            await DeleteAsync(gone).ConfigureAwait(false);
        }
        foreach (var row in stuck)
        {
            var id = Str(row, "unid")!;
            try { await DeleteAsync(id).ConfigureAwait(false); }
            catch (TopdeskApiException ex) when (ex.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests))
            {
                // It must not hold back the other rows. The change does not call it deleted, and the next comparison finds it again.
                _logger.LogWarning("TOPdesk refused to delete row {Row} of grid {Grid} ({Status}), which it shows although the asset does not list it.", id, grid.Name, (int)ex.StatusCode);
                change = change with { After = [.. change.After, change.Before[existing.IndexOf(row)]] };
            }
        }

        foreach (var index in toCreate)
        {
            var body = BuildFieldPayload(wanted[index]);
            body["type_id"] = grid.RowTemplateId;
            var created = await SendAsync(HttpMethod.Post, AssetApi + "assets", body, ct).ConfigureAwait(false) as JsonObject;
            final[index] = Str(created, "id") ?? Str(created?["data"] as JsonObject, "unid") ?? Str(created?["data"] as JsonObject, "id") ?? Str(created, "unid")
                           ?? throw new InvalidOperationException("TOPdesk did not return the ID of the new grid row.");
        }

        // The host lists the rows in the order of the grid.
        var ids = final.Select(x => x!).ToList();
        if (ids.SequenceEqual(remaining)) return change;
        var update = new JsonObject { ["unid"] = assetId, [grid.FieldId] = new JsonArray(ids.Select(x => (JsonNode?)x).ToArray()).ToJsonString() };
        if (etag is not null) update["@etag"] = etag;
        await SendAsync(HttpMethod.Post, hostPath, update, ct).ConfigureAwait(false);
        return change;

        async Task DeleteAsync(string gone)
        {
            var body = new JsonObject { ["unid"] = assetId, ["@etag"] = etag, [grid.FieldId] = new JsonArray(remaining.Select(x => (JsonNode?)x).ToArray()).ToJsonString() };
            var result = await SendAsync(HttpMethod.Post, AssetApi + "assets/deleteGridFieldAsset?assetId=" + Uri.EscapeDataString(gone)
                + "&hostAssetId=" + Uri.EscapeDataString(assetId), body, ct, allowNotFound: true).ConfigureAwait(false) as JsonObject;
            etag = Str(result, "etag") ?? etag;
        }

        static string Norm(string? v) => (v ?? "").Trim();
    }

    /// <summary>The rows the grid has and the ones it gets, under TopFeed's keys. Without new rows nothing says what the other columns are: they go by their name.</summary>
    private static GridChange Change(IReadOnlyList<IReadOnlyDictionary<string, string?>> rows, IReadOnlyList<string> rowKey, List<GridColumn> columns,
        List<JsonObject> existing, List<Dictionary<string, string?>> wanted)
    {
        var names = (rows.Count > 0 ? rows.SelectMany(r => r.Keys) : rowKey).Distinct(StringComparer.Ordinal)
            .Select(k => (Key: k, Column: FindColumn(columns, k).Id)).Where(n => n.Column is not null).ToList();
        if (rows.Count == 0) names.AddRange(columns.Where(c => names.All(n => n.Column != c.Id)).Select(c => (c.Name ?? c.Id!, c.Id)).ToList());
        names = names.DistinctBy(n => n.Key, StringComparer.Ordinal).ToList();
        return new GridChange(
            existing.Select(e => (IReadOnlyDictionary<string, string?>)names.ToDictionary(n => n.Key, n => Str(e, n.Column!))).ToList(),
            wanted.Select(w => (IReadOnlyDictionary<string, string?>)names.ToDictionary(n => n.Key, n => w.GetValueOrDefault(n.Column!))).ToList());
    }

    private async Task<(List<GridColumn> Columns, List<JsonObject> Rows)> ReadGridAsync(string assetId, string fieldId, CancellationToken ct)
    {
        var values = await SendAsync(HttpMethod.Get, AssetApi + "assets/getGridFieldValues?assetId=" + Uri.EscapeDataString(assetId)
            + "&fieldId=" + Uri.EscapeDataString(fieldId), null, ct).ConfigureAwait(false) as JsonObject;
        var columns = (values?["columns"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(c => new GridColumn(Str(c, "fieldName"), Str(c, "displayName"),
                (c["properties"] as JsonObject)?["maxLength"] is JsonValue mv && mv.TryGetValue<int>(out var m) ? m : null))
            .Where(c => c.Id is not null).ToList();
        var existing = (values?["dataSet"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(r => Str(r, "unid") is not null && Bool(r, "archived") != true).ToList();
        return (columns, existing);
    }

    private readonly record struct GridColumn(string? Id, string? Name, int? Max);

    /// <summary>The column that stands for one of TopFeed's keys: by its ID, else its name, else a similar spelling.</summary>
    private static GridColumn FindColumn(List<GridColumn> columns, string key)
    {
        var col = columns.FirstOrDefault(c => string.Equals(c.Id, key, StringComparison.OrdinalIgnoreCase));
        if (col.Id is not null) return col;
        col = columns.FirstOrDefault(c => string.Equals(c.Name, key, StringComparison.OrdinalIgnoreCase));
        return col.Id is not null ? col : columns.FirstOrDefault(c => SameColumn(c.Id, key) || SameColumn(c.Name, key));
    }

    /// <summary>A row with the IDs of the grid's columns as keys; values are cut to what the column takes, keys without a column are left out.</summary>
    private static Dictionary<string, string?> ToColumns(IReadOnlyDictionary<string, string?> source, List<GridColumn> columns)
    {
        var row = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (key, value) in source)
        {
            var col = FindColumn(columns, key);
            if (col.Id is null) continue;
            row[col.Id] = value is not null && col.Max is { } max && value.Length > max ? value[..max] : value;
        }
        return row;
    }

    public async Task<GridDifference> CompareGridAsync(string assetId, string gridFieldId, IReadOnlyList<IReadOnlyDictionary<string, string?>> rows,
        IReadOnlyList<string>? rowKey, CancellationToken ct)
    {
        // The field ID of the grid is all that is needed. A grid chosen by its title is looked up on the asset first.
        var fieldId = gridFieldId.Trim();
        if (!fieldId.StartsWith(GridFieldPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var host = await SendAsync(HttpMethod.Get, AssetApi + "assets/" + Uri.EscapeDataString(assetId), null, ct).ConfigureAwait(false) as JsonObject;
            fieldId = (host is null ? null : FindGrid(host, gridFieldId))?.FieldId
                ?? throw new InvalidOperationException($"The asset has no data grid '{gridFieldId}'.");
        }
        var (columns, existing) = await ReadGridAsync(assetId, fieldId, ct).ConfigureAwait(false);
        var wanted = rows.Select(r => ToColumns(r, columns)).ToList();
        var ids = wanted.SelectMany(w => w.Keys).Distinct(StringComparer.Ordinal).ToList();
        return GridDifference.Of(existing.Select(e => (IReadOnlyDictionary<string, string?>)ids.ToDictionary(c => c, c => Str(e, c))).ToList(), wanted,
            (rowKey ?? []).Select(k => FindColumn(columns, k).Id).OfType<string>().Distinct().ToList());
    }

    internal sealed record GridField(string FieldId, string Name, string RowTemplateId);

    /// <summary>
    /// The grid of the asset that the mapping names: by its field ID (<c>@gridwidgetfield_…</c>), the widget ID alone,
    /// or its title. The row template is in <c>fields[…].properties.templateId</c>.
    /// </summary>
    internal static GridField? FindGrid(JsonObject asset, string configured)
    {
        var fields = asset["fields"] as JsonObject;
        var grids = (fields ?? []).Where(kv => kv.Key.StartsWith(GridFieldPrefix, StringComparison.OrdinalIgnoreCase) && kv.Value is JsonObject)
            .Select(kv => (Key: kv.Key, Def: (JsonObject)kv.Value!)).ToList();
        // A grid whose definition the response leaves out still shows in the data and the widgets of the card.
        foreach (var key in ((asset["data"] as JsonObject) ?? []).Select(kv => kv.Key).Where(k => k.StartsWith(GridFieldPrefix, StringComparison.OrdinalIgnoreCase)))
            if (grids.All(g => g.Key != key)) grids.Add((key, new JsonObject()));
        var c = configured.Trim();
        var match = grids.FirstOrDefault(g => string.Equals(g.Key, c, StringComparison.OrdinalIgnoreCase)
                                              || string.Equals(g.Key[GridFieldPrefix.Length..], c, StringComparison.OrdinalIgnoreCase));
        if (match.Key is null)
        {
            var titles = WidgetTitles(asset);
            match = grids.FirstOrDefault(g => string.Equals(Str(g.Def, "displayName") ?? titles.GetValueOrDefault(g.Key), c, StringComparison.OrdinalIgnoreCase));
        }
        if (match.Key is null) return null;
        var template = Str(match.Def["properties"] as JsonObject, "templateId")
                       ?? throw new InvalidOperationException($"TOPdesk did not say which template the rows of the grid '{c}' have.");
        return new GridField(match.Key, Str(match.Def, "displayName") ?? WidgetTitles(asset).GetValueOrDefault(match.Key) ?? c, template);
    }

    private const string GridFieldPrefix = "@gridwidgetfield_";

    private static Dictionary<string, string> WidgetTitles(JsonObject asset)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Walk(JsonNode? n)
        {
            switch (n)
            {
                case JsonObject o:
                    if (Str(o, "fieldId") is { } f && f.StartsWith(GridFieldPrefix, StringComparison.OrdinalIgnoreCase) && Str(o, "title") is { } t) result.TryAdd(f, t);
                    foreach (var kv in o) Walk(kv.Value);
                    break;
                case JsonArray a:
                    foreach (var x in a) Walk(x);
                    break;
            }
        }
        Walk(asset["metadata"]);
        return result;
    }

    /// <summary>The row IDs the host lists: an array, or a string holding one (as TOPdesk takes it in a write).</summary>
    private static List<string> ListIds(JsonObject asset, string fieldId)
    {
        var node = (asset["data"] as JsonObject)?[fieldId];
        if (node is JsonValue v && v.TryGetValue<string>(out var s) && s.TrimStart().StartsWith('['))
            node = JsonNode.Parse(s);
        return node is JsonArray a ? a.Select(x => x is JsonValue xv && xv.TryGetValue<string>(out var id) ? id : null).OfType<string>().ToList() : [];
    }

    // ------------------------------------------------------------------ asset links

    /// <summary>Parent/child link: <c>POST /assetmgmt/assetLinks</c> {sourceId, targetId, type: "child"}. TOPdesk refuses one that exists.</summary>
    public async Task LinkAsync(string parentId, string childId, CancellationToken ct)
    {
        if ((await GetLinkIdsAsync(parentId, childId, ct).ConfigureAwait(false)).Count > 0) return;
        var body = new JsonObject { ["sourceId"] = parentId, ["targetId"] = childId, ["type"] = "child" };
        await SendAsync(HttpMethod.Post, AssetApi + "assetLinks", body, ct).ConfigureAwait(false);
    }

    public async Task UnlinkAsync(string parentId, string childId, CancellationToken ct)
    {
        foreach (var linkId in await GetLinkIdsAsync(parentId, childId, ct).ConfigureAwait(false))
            await SendAsync(HttpMethod.Delete, AssetApi + "assetLinks/" + Uri.EscapeDataString(linkId), null, ct, allowNotFound: true).ConfigureAwait(false);
    }

    /// <summary>
    /// The parent/child links between two assets. <c>GET /assetmgmt/assetLinks</c> answers with the linked assets:
    /// {linkId, linkType: "child" or "parent", assetId, capabilityId, type: the name of the asset's template}. A link
    /// with a capabilityId is one of a link type, not parent/child.
    /// </summary>
    private async Task<IReadOnlyList<string>> GetLinkIdsAsync(string parentId, string childId, CancellationToken ct)
    {
        var node = await SendAsync(HttpMethod.Get, AssetApi + "assetLinks?sourceId=" + Uri.EscapeDataString(parentId) + "&targetId=" + Uri.EscapeDataString(childId),
            null, ct, allowNotFound: true).ConfigureAwait(false);
        return DataSet(node).OfType<JsonObject>()
            .Where(l => string.Equals(Str(l, "assetId"), childId, StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(Str(l, "capabilityId"))
                        && !string.Equals(Str(l, "linkType"), "parent", StringComparison.OrdinalIgnoreCase))
            .Select(l => Str(l, "linkId")).OfType<string>().ToList();
    }

    public async Task<IReadOnlyList<(string Id, string Name)>> GetLinkTypesAsync(CancellationToken ct)
    {
        var node = await SendAsync(HttpMethod.Get, AssetApi + "capabilities", null, ct).ConfigureAwait(false);
        return DataSet(node).OfType<JsonObject>().Where(o => Bool(o, "archived") != true)
            .Select(o => (Id: Str(o, "id") ?? Str(o, "unid") ?? "", Name: Str(o, "text") ?? Str(o, "name") ?? Str(o, "id") ?? ""))
            .Where(t => t.Id.Length > 0).OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<IReadOnlyList<string>> GetLinksAsync(string assetId, string linkTypeId, CancellationToken ct)
    {
        var node = await SendAsync(HttpMethod.Get, AssetApi + "assetLinks?sourceId=" + Uri.EscapeDataString(assetId) + "&capabilityId=" + Uri.EscapeDataString(linkTypeId),
            null, ct).ConfigureAwait(false);
        return DataSet(node).OfType<JsonObject>()
            .Where(l => string.Equals(Str(l, "capabilityId"), linkTypeId, StringComparison.OrdinalIgnoreCase))
            .Select(l => Str(l, "assetId")).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// <c>PUT /assetmgmt/import/assets/{id}/links/outgoing/{linkType}</c>: the list is the wanted state, so one call links
    /// and unlinks. Single assets TOPdesk could not link are listed in an answer with status 200.
    /// </summary>
    public async Task<IReadOnlyList<string>> SetLinksAsync(string assetId, string linkTypeId, IReadOnlyCollection<string> targetIds, CancellationToken ct)
    {
        var path = $"{AssetApi}import/assets/{Uri.EscapeDataString(assetId)}/links/outgoing/{Uri.EscapeDataString(linkTypeId)}";
        var body = new JsonObject { ["ids"] = new JsonArray(targetIds.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray()) };
        JsonNode? node;
        try { node = await SendAsync(HttpMethod.Put, path, body, ct).ConfigureAwait(false); }
        catch (TopdeskApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new TopdeskApiException(ex.StatusCode, "PUT", "links/outgoing",
                "The template of the asset needs the relationships widget and must offer the chosen link type; an archived asset cannot be linked.");
        }
        return new[] { "linkErrors", "unlinkErrors" }.SelectMany(k => ((node as JsonObject)?[k] as JsonArray ?? []).OfType<JsonObject>())
            .Select(e => Str(e, "id") ?? "?").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    // ------------------------------------------------------------------ incidents

    public async Task<string> CreateIncidentAsync(TopdeskIncidentRequest request, CancellationToken ct)
    {
        var node = await SendAsync(HttpMethod.Post, IncidentApi, BuildIncidentPayload(request), ct).ConfigureAwait(false);
        var o = node as JsonObject;
        return Str(o, "number") ?? Str(o, "id") ?? throw new InvalidOperationException("TOPdesk did not return the incident number.");
    }

    /// <summary>
    /// Incident body for <c>POST /tas/api/incidents</c>. briefDescription is plain text (max 80 characters); the request
    /// text is HTML-encoded with line breaks as <c>&lt;br&gt;</c>, because TOPdesk renders a subset of HTML in it.
    /// Unverified: confirm in M0 TOPdesk spike whether category/operatorGroup accept <c>name</c> lookups (we send
    /// <c>id</c> when the value is a GUID) and the maximum request length.
    /// </summary>
    internal static JsonObject BuildIncidentPayload(TopdeskIncidentRequest r)
    {
        var body = new JsonObject
        {
            ["briefDescription"] = Truncate(StripControl(r.BriefDescription), 80),
            ["request"] = EncodeHtmlMax(r.Request, MaxIncidentRequestLength),
        };
        if (!string.IsNullOrWhiteSpace(r.CallerEmail)) body["callerLookup"] = new JsonObject { ["email"] = r.CallerEmail };
        else body["caller"] = new JsonObject { ["dynamicName"] = "TopFeed" };
        if (!string.IsNullOrWhiteSpace(r.Category)) body["category"] = Lookup(r.Category);
        if (!string.IsNullOrWhiteSpace(r.OperatorGroup)) body["operatorGroup"] = Lookup(r.OperatorGroup);
        return body;

        static JsonObject Lookup(string v) => Guid.TryParse(v, out _) ? new JsonObject { ["id"] = v } : new JsonObject { ["name"] = v };
    }

    // ------------------------------------------------------------------ transport

    private async Task<JsonNode?> SendAsync(HttpMethod method, string relative, JsonNode? body, CancellationToken ct, bool allowNotFound = false,
        string accept = "application/json")
    {
        var uri = new Uri(_baseUri, relative);
        var json = body?.ToJsonString();
        using var response = await _throttle.SendAsync(async token =>
        {
            using var request = new HttpRequestMessage(method, uri);
            request.Headers.Authorization = _auth;
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
            if (json is not null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            return await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        // Log path only: no query values, no headers, no bodies.
        _logger.LogDebug("TOPdesk {Method} {Path} -> {Status}", method.Method, uri.AbsolutePath, (int)response.StatusCode);

        if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return null;
        var text = response.Content is null ? "" : await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("TOPdesk {Method} {Path} failed with {Status}", method.Method, uri.AbsolutePath, (int)response.StatusCode);
            throw new TopdeskApiException(response.StatusCode, method.Method, uri.AbsolutePath, Truncate(StripControl(text), MaxErrorExcerpt),
                response.StatusCode == HttpStatusCode.BadRequest ? TopdeskApiException.ParseFieldErrors(text) : null);
        }
        return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
    }

    // ------------------------------------------------------------------ JSON helpers

    internal static IReadOnlyList<JsonNode?> DataSet(JsonNode? node) => node switch
    {
        JsonArray a => a.ToList(),
        JsonObject o when o["dataSet"] is JsonArray a => a.ToList(),
        JsonObject o when o["results"] is JsonArray a => a.ToList(),
        _ => [],
    };

    private static string? Str(JsonObject? o, string key) =>
        o is not null && o.TryGetPropertyValue(key, out var v) && v is JsonValue jv
            ? (jv.TryGetValue<string>(out var s) ? s : jv.ToJsonString())
            : null;

    private static bool? Bool(JsonObject? o, string key) =>
        o is not null && o.TryGetPropertyValue(key, out var v) && v is JsonValue jv && jv.TryGetValue<bool>(out var b) ? b : null;

    private static DateTimeOffset? Date(JsonObject? o, string key) =>
        Str(o, key) is { } s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;

    /// <summary>A data grid: type "grid…", or the ID list field TOPdesk keeps a grid widget in (<c>@gridwidgetfield_…</c>).</summary>
    private static bool IsGridType(string type) =>
        type.Contains("grid", StringComparison.OrdinalIgnoreCase) || string.Equals(type, "assetIdListField", StringComparison.OrdinalIgnoreCase);

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    /// <summary>The incident request text as TOPdesk gets it: HTML-encoded, line breaks as <c>&lt;br&gt;</c>. Longer than the plain text.</summary>
    internal static string EncodeIncidentHtml(string text) => WebUtility.HtmlEncode(text).Replace("\r\n", "\n").Replace("\n", "<br>");

    /// <summary>HTML-encodes text with <c>&lt;br&gt;</c> line breaks and enforces <paramref name="max"/> on the encoded output without splitting entities or tags.</summary>
    private static string EncodeHtmlMax(string text, int max)
    {
        var encoded = EncodeIncidentHtml(text);
        if (encoded.Length <= max) return encoded;
        var cut = max;
        // Avoid slicing inside an HTML entity (&...;) or <br> tag.
        var lastAmp = encoded.LastIndexOf('&', cut - 1, Math.Min(cut, 10));
        if (lastAmp >= 0 && encoded.IndexOf(';', lastAmp, cut - lastAmp) < 0) cut = lastAmp;
        var lastLt = encoded.LastIndexOf('<', cut - 1, Math.Min(cut, 4));
        if (lastLt >= 0 && encoded.IndexOf('>', lastLt, cut - lastLt) < 0) cut = lastLt;
        return encoded[..cut];
    }

    private static string StripControl(string s) =>
        new(s.Select(c => char.IsControl(c) ? ' ' : c).ToArray());
}
