using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using TopFeed.Sources.Fake;
using TopFeed.Infrastructure.Integrations;

namespace TopFeed.Infrastructure.Topdesk;

/// <summary>One write against the fake TOPdesk (kind: update, create, status, grid, link, unlink, incident).</summary>
public sealed record FakeTopdeskWrite(string Kind, string Target, IReadOnlyDictionary<string, string?> Payload, DateTimeOffset At);

/// <summary>
/// Thread-safe in-memory TOPdesk seeded from <see cref="FakeFleet"/> (only devices with <c>InTopdesk</c>). Field IDs are
/// stable and readable (<c>serial</c>, <c>hostname</c>, ...); template IDs are <c>tpl-computer</c>, <c>tpl-server</c>,
/// <c>tpl-phone</c>, <c>tpl-tablet</c>, <c>tpl-software</c>. Writes are validated like the real API (unknown asset → 404,
/// unknown field → 400) and recorded in <see cref="Writes"/>. <see cref="Shared"/> keeps state between sync runs.
/// </summary>
public sealed class FakeTopdeskClient : ITopdeskClient
{
    public const string ComputerTemplateId = "tpl-computer";
    /// <summary>A second computer template without assets, for setups with Notebook and Desktop templates.</summary>
    public const string NotebookTemplateId = "tpl-notebook";
    public const string ServerTemplateId = "tpl-server";
    public const string PhoneTemplateId = "tpl-phone";
    public const string TabletTemplateId = "tpl-tablet";
    public const string SoftwareTemplateId = "tpl-software";
    /// <summary>The checkbox of the software template that allows TopFeed to remove an unused asset.</summary>
    public const string RemovalField = "delete_if_unused";
    public const string InstalledOnGridField = "installed_on";
    /// <summary>The text field for the key of the asset's card, on the hardware templates and the software template.</summary>
    public const string CardKeyField = "topfeed_card_key";

    private static readonly Lazy<FakeTopdeskClient> SharedInstance = new(() => new FakeTopdeskClient(FakeFleet.Default));

    /// <summary>Process-wide instance used by <see cref="TopdeskClientFactory"/> for fake integrations.</summary>
    public static FakeTopdeskClient Shared => SharedInstance.Value;

    private readonly object _lock = new();
    private readonly FakeFleet _fleet;
    private readonly TimeProvider _time;
    private readonly Dictionary<string, FakeAsset> _assets = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _links = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string Asset, string Field), List<IReadOnlyDictionary<string, string?>>> _grids = new();
    private readonly List<FakeTopdeskWrite> _writes = [];
    private readonly HashSet<string> _hidden = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _failGet = new(StringComparer.OrdinalIgnoreCase);
    private int _nextAssetNumber;
    private int _nextIncidentNumber;

    public const string SourcesGridField = "topfeed_sources";
    public const string SoftwareGridField = "topfeed_software";
    public const string NetworkGridField = "topfeed_network";
    public const string DrivesGridField = "topfeed_drives";
    public const string AccountsGridField = "topfeed_accounts";
    public IReadOnlyList<TopdeskTemplate> Templates { get; } = BuildTemplates();

    public FakeTopdeskClient(FakeFleet fleet, TimeProvider? timeProvider = null)
    {
        _fleet = fleet;
        _time = timeProvider ?? TimeProvider.System;
        Seed();
    }

    /// <summary>Device index → TOPdesk asset ID (deterministic).</summary>
    public static string AssetIdFor(int deviceIndex) => $"00000000-0000-4000-8000-{deviceIndex:000000000000}";

    /// <summary>Snapshot of all writes since the last <see cref="Reset"/>.</summary>
    public IReadOnlyList<FakeTopdeskWrite> Writes { get { lock (_lock) return _writes.ToList(); } }

    public int AssetCount { get { lock (_lock) return _assets.Count; } }

    /// <summary>Deletes an asset as someone would in TOPdesk (for tests).</summary>
    public bool RemoveAsset(string id) { lock (_lock) return _assets.Remove(id); }

    /// <summary>Moves an asset to another template as someone would in TOPdesk (for tests).</summary>
    public bool MoveAsset(string id, string templateId)
    {
        lock (_lock)
        {
            if (!_assets.TryGetValue(id, out var a) || Templates.All(t => t.Id != templateId)) return false;
            a.TemplateId = templateId;
            a.ModifiedAt = _time.GetUtcNow();
            return true;
        }
    }

    /// <summary>Leaves an asset out of the asset list although it exists: a read that returns only part of the inventory (for tests).</summary>
    public void HideFromList(string id, bool hidden = true) { lock (_lock) { if (hidden) _hidden.Add(id); else _hidden.Remove(id); } }

    /// <summary>Date fields come back as timestamps, as a real TOPdesk returns them, and not as they were written (for tests).</summary>
    public bool DatesAsTimestamps { get; set; }

    /// <summary>Reading a single asset leaves out its empty fields instead of returning them as null (for tests).</summary>
    public bool OmitEmptyFields { get; set; }

    /// <summary>Makes reading this single asset fail (for tests).</summary>
    /// <summary>Grid writes answer 500, as a TOPdesk that does not take the grid in this form.</summary>
    public bool FailGridWrites { get; set; }
    public int GridWriteAttempts { get; private set; }
    /// <summary>
    /// Columns of a grid field (field ID → column IDs). A grid listed here keeps only the values of its columns, as
    /// TOPdesk does; unlisted grids keep everything and report no columns.
    /// </summary>
    public Dictionary<string, List<string>> GridColumns { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Task<IReadOnlyList<(string Id, string? Name)>?> GetGridColumnsAsync(string assetId, string gridFieldId, CancellationToken ct)
    {
        lock (_lock)
            return Task.FromResult<IReadOnlyList<(string Id, string? Name)>?>(GridColumns.TryGetValue(gridFieldId, out var cols)
                ? cols.Select(c => (c, (string?)c)).ToList() : null);
    }

    public void FailGetAsset(string id, bool fail = true) { lock (_lock) { if (fail) _failGet.Add(id); else _failGet.Remove(id); } }

    /// <summary>Current rows of a grid field (copy).</summary>
    public IReadOnlyList<IReadOnlyDictionary<string, string?>> GetGrid(string assetId, string gridFieldId)
    {
        lock (_lock) return _grids.TryGetValue((assetId, gridFieldId), out var rows) ? rows.ToList() : [];
    }

    /// <summary>Restores the seeded state and clears the write log.</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _assets.Clear();
            _links.Clear();
            _grids.Clear();
            _writes.Clear();
            _hidden.Clear();
            _failGet.Clear();
            Seed();
        }
    }

    // ------------------------------------------------------------------ ITopdeskClient

    public Task<ConnectionTestResult> TestAsync(CancellationToken ct) =>
        Task.FromResult(new ConnectionTestResult(true, $"Fake TOPdesk: {AssetCount} assets, {Templates.Count} templates."));

    public Task<IReadOnlyList<TopdeskTemplate>> GetTemplatesAsync(CancellationToken ct) => Task.FromResult(Templates);

    public async IAsyncEnumerable<TopdeskAsset> GetAssetsAsync(IReadOnlyCollection<string> templateIds, DateTimeOffset? modifiedSince,
        [EnumeratorCancellation] CancellationToken ct)
    {
        List<TopdeskAsset> snapshot;
        lock (_lock)
        {
            snapshot = _assets.Values
                .Where(a => templateIds.Contains(a.TemplateId, StringComparer.OrdinalIgnoreCase) && !_hidden.Contains(a.Id))
                .Where(a => modifiedSince is null || a.ModifiedAt >= modifiedSince)
                .OrderBy(a => a.Id, StringComparer.Ordinal)
                .Select(ToAsset)
                .ToList();
        }
        foreach (var a in snapshot)
        {
            ct.ThrowIfCancellationRequested();
            yield return a;
        }
        await Task.CompletedTask;
    }

    public Task<TopdeskAsset?> GetAssetAsync(string id, CancellationToken ct)
    {
        lock (_lock)
        {
            if (_failGet.Contains(id)) throw new TopdeskApiException(System.Net.HttpStatusCode.ServiceUnavailable, "GET", "assets/{id}", null);
            var asset = _assets.TryGetValue(id, out var a) ? ToAsset(a) : null;
            return Task.FromResult(asset is not null && OmitEmptyFields ? asset with { Fields = asset.Fields.Where(f => f.Value is not null).ToDictionary() } : asset);
        }
    }

    public Task UpdateAssetAsync(string id, IReadOnlyDictionary<string, string?> fields, CancellationToken ct)
    {
        lock (_lock)
        {
            var asset = Get(id);
            ValidateFields(asset.TemplateId, fields);
            foreach (var (k, v) in fields)
            {
                if (k == "name") asset.Name = v ?? asset.Name;
                else asset.Fields[k] = v;
            }
            asset.ModifiedAt = _time.GetUtcNow();
            Record("update", id, fields);
        }
        return Task.CompletedTask;
    }

    /// <summary>Longest asset name TOPdesk takes (null: any). A longer one is refused as TOPdesk does it.</summary>
    public int? NameMaxLength { get; set; }
    /// <summary>The field endpoint gives no maximum length (older TOPdesk, or no permission).</summary>
    public bool NoFieldLengths { get; set; }

    public Task<int?> GetTextFieldMaxLengthAsync(string fieldId, CancellationToken ct) =>
        Task.FromResult(!NoFieldLengths && string.Equals(fieldId, "name", StringComparison.OrdinalIgnoreCase) ? NameMaxLength : null);

    /// <summary>Asset-IDs of assets in templates TopFeed does not read: they count for uniqueness and name searches.</summary>
    public List<string> OtherAssetNames { get; } = [];
    /// <summary>When set, a create with an Asset-ID another asset has is refused, as TOPdesk does.</summary>
    public bool RefuseDuplicateNames { get; set; }
    /// <summary>When set, the name search is refused (an older TOPdesk without nameFragment, say).</summary>
    public bool NoNameSearch { get; set; }

    public Task<IReadOnlyList<string>> GetAssetNamesAsync(string fragment, CancellationToken ct)
    {
        if (NoNameSearch) throw new TopdeskApiException(HttpStatusCode.BadRequest, "GET", "/tas/api/assetmgmt/assets", "Unknown parameter nameFragment");
        lock (_lock)
            return Task.FromResult<IReadOnlyList<string>>(_assets.Values.Select(a => a.Name).Concat(OtherAssetNames)
                .Where(n => n.Contains(fragment, StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToList());
    }

    /// <summary>Templates that number their assets: a create without a name of its own gets "A-0001" and so on.</summary>
    public HashSet<string> NumberedTemplates { get; } = new(StringComparer.Ordinal);
    private int _numbered;

    public Task<string> CreateAssetAsync(string templateId, string name, IReadOnlyDictionary<string, string?> fields, CancellationToken ct, bool keepName = false)
    {
        lock (_lock)
        {
            if (!keepName && NumberedTemplates.Contains(templateId)) name = $"A-{++_numbered:0000}";
            if (NameMaxLength is { } maxName && name.Length > maxName)
                throw new TopdeskApiException(HttpStatusCode.BadRequest, "POST", "/tas/api/assetmgmt/assets",
                    "{\"errors\":[{\"fieldName\":\"name\",\"fieldTitle\":\"Asset-ID\",\"message\":\"Feldwert ist zu lang\"}]}");
            if (RefuseDuplicateNames && (_assets.Values.Any(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase))
                                         || OtherAssetNames.Contains(name, StringComparer.OrdinalIgnoreCase)))
                throw new TopdeskApiException(HttpStatusCode.BadRequest, "POST", "/tas/api/assetmgmt/assets",
                    "{\"errors\":[{\"fieldName\":\"name\",\"fieldTitle\":\"Asset-ID\",\"message\":\"Wert muss eindeutig sein\"}]}");
            var tpl = Templates.FirstOrDefault(t => t.Id == templateId)
                ?? throw new TopdeskApiException(HttpStatusCode.BadRequest, "POST", "/tas/api/assetmgmt/assets", $"Unknown template '{templateId}'.");
            ValidateFields(tpl.Id, fields);
            var id = AssetIdFor(_nextAssetNumber++);
            var asset = new FakeAsset(id, name, tpl.Id, "in use", _time.GetUtcNow());
            foreach (var (k, v) in fields) if (k != "name") asset.Fields[k] = v;
            _assets[id] = asset;
            var payload = new Dictionary<string, string?>(fields) { ["@template"] = templateId, ["@name"] = name };
            Record("create", id, payload);
            return Task.FromResult(id);
        }
    }

    public Task SetStatusAsync(string id, string status, CancellationToken ct)
    {
        lock (_lock)
        {
            var asset = Get(id);
            var before = asset.Archived ? "archived" : asset.Status;
            asset.Archived = string.Equals(status, "archived", StringComparison.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(status)) asset.Status = status;
            asset.ModifiedAt = _time.GetUtcNow();
            Record("status", id, new Dictionary<string, string?> { ["before"] = before, ["status"] = status });
        }
        return Task.CompletedTask;
    }

    public Task ArchiveAssetAsync(string id, string? reasonId, CancellationToken ct)
    {
        lock (_lock)
        {
            var asset = Get(id);
            asset.Archived = true;
            asset.Status = "archived";
            asset.ModifiedAt = _time.GetUtcNow();
            Record("archive", id, new Dictionary<string, string?> { ["reasonId"] = reasonId });
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<(string Id, string Name)>> GetArchivingReasonsAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<(string Id, string Name)>>([("reason-unused", "No longer in use"), ("reason-replaced", "Replaced")]);

    public Task DeleteAssetAsync(string id, CancellationToken ct)
    {
        lock (_lock)
        {
            Get(id);
            _assets.Remove(id);
            Record("delete", id, new Dictionary<string, string?>());
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<(string Id, string Name)>?> GetDropdownOptionsAsync(string fieldId, CancellationToken ct)
    {
        var field = Templates.SelectMany(t => t.Fields).FirstOrDefault(f => f.Id == fieldId && f.Options.Count > 0);
        return Task.FromResult<IReadOnlyList<(string Id, string Name)>?>(field?.Options.ToList());
    }

    public Task<GridChange> SetGridAsync(string assetId, string gridFieldId, IReadOnlyList<IReadOnlyDictionary<string, string?>> rows, IReadOnlyList<string>? rowKey, CancellationToken ct)
    {
        lock (_lock)
        {
            GridWriteAttempts++;
            if (FailGridWrites) throw new TopdeskApiException(HttpStatusCode.InternalServerError, "POST", $"/tas/api/assetmgmt/assets/{assetId}", null);
            var asset = Get(assetId);
            var field = Templates.First(t => t.Id == asset.TemplateId).Fields.FirstOrDefault(f => f.Id == gridFieldId);
            if (field is null || field.Type != "grid")
                throw new TopdeskApiException(HttpStatusCode.BadRequest, "POST", "/tas/api/assetmgmt/assets/{id}", $"'{gridFieldId}' is not a grid field.");
            var columns = GridColumns.GetValueOrDefault(gridFieldId);
            var before = _grids.GetValueOrDefault((assetId, gridFieldId)) ?? [];
            _grids[(assetId, gridFieldId)] = rows.Select(r => (IReadOnlyDictionary<string, string?>)new Dictionary<string, string?>(
                r.Where(kv => columns is null || columns.Any(c => TopdeskClient.SameColumn(c, kv.Key)))
                    .Select(kv => KeyValuePair.Create(kv.Key, StoreGridValue is { } store ? store(kv.Key, kv.Value) : kv.Value)))).ToList();
            asset.ModifiedAt = _time.GetUtcNow();
            Record("grid", $"{assetId}/{gridFieldId}", new Dictionary<string, string?>
            {
                ["rowCount"] = rows.Count.ToString(CultureInfo.InvariantCulture),
                ["rows"] = JsonSerializer.Serialize(rows),
            });
            return Task.FromResult(new GridChange(before.ToList(),
                rows.Select(r => (IReadOnlyDictionary<string, string?>)r.Where(kv => columns is null || columns.Any(c => TopdeskClient.SameColumn(c, kv.Key))).ToDictionary()).ToList()));
        }
    }

    /// <summary>How often the rows of a grid were compared, and whether that fails (for tests).</summary>
    public int GridCompares { get; private set; }
    public bool FailGridCompares { get; set; }
    /// <summary>Changes a value on its way into a grid, as a column of another type does in TOPdesk (for tests).</summary>
    public Func<string, string?, string?>? StoreGridValue { get; set; }

    public Task<GridDifference> CompareGridAsync(string assetId, string gridFieldId, IReadOnlyList<IReadOnlyDictionary<string, string?>> rows, IReadOnlyList<string>? rowKey, CancellationToken ct)
    {
        lock (_lock)
        {
            GridCompares++;
            if (FailGridCompares) throw new TopdeskApiException(HttpStatusCode.InternalServerError, "GET", "/tas/api/assetmgmt/assets/getGridFieldValues", null);
            Get(assetId);
            var columns = GridColumns.GetValueOrDefault(gridFieldId);
            bool Has(string key) => columns is null || columns.Any(c => TopdeskClient.SameColumn(c, key));
            return Task.FromResult(GridDifference.Of(_grids.GetValueOrDefault((assetId, gridFieldId)) ?? [],
                rows.Select(r => (IReadOnlyDictionary<string, string?>)r.Where(kv => Has(kv.Key)).ToDictionary()).ToList(), (rowKey ?? []).Where(Has).ToList()));
        }
    }

    /// <summary>Test helper: changes the rows of a grid as someone does by hand in TOPdesk.</summary>
    public void EditGrid(string assetId, string gridFieldId, Action<List<IReadOnlyDictionary<string, string?>>> edit) { lock (_lock) edit(_grids[(assetId, gridFieldId)]); }

    public Task LinkAsync(string parentId, string childId, CancellationToken ct)
    {
        lock (_lock)
        {
            Get(parentId); Get(childId);
            if (!_links.TryGetValue(parentId, out var children)) _links[parentId] = children = new(StringComparer.OrdinalIgnoreCase);
            if (children.Add(childId)) Record("link", parentId, new Dictionary<string, string?> { ["child"] = childId });
        }
        return Task.CompletedTask;
    }

    public Task UnlinkAsync(string parentId, string childId, CancellationToken ct)
    {
        lock (_lock)
        {
            if (_links.TryGetValue(parentId, out var children) && children.Remove(childId))
                Record("unlink", parentId, new Dictionary<string, string?> { ["child"] = childId });
        }
        return Task.CompletedTask;
    }

    public const string InstalledOnLinkType = "link-installed-on";
    /// <summary>Assets that cannot be linked, as when their template has no relationships widget (for tests).</summary>
    public HashSet<string> Unlinkable { get; } = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string Asset, string LinkType), List<string>> _typedLinks = new();

    public Task<IReadOnlyList<(string Id, string Name)>> GetLinkTypesAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<(string Id, string Name)>>([("link-depends-on", "Depends on"), (InstalledOnLinkType, "Installed on")]);

    public Task<IReadOnlyList<string>> SetLinksAsync(string assetId, string linkTypeId, IReadOnlyCollection<string> targetIds, CancellationToken ct)
    {
        lock (_lock)
        {
            if (Get(assetId).Archived) throw new TopdeskApiException(HttpStatusCode.NotFound, "PUT", "links/outgoing", "The specified asset is archived.");
            var refused = targetIds.Where(t => Unlinkable.Contains(t) || !_assets.ContainsKey(t)).ToList();
            _typedLinks[(assetId, linkTypeId)] = targetIds.Except(refused, StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToList();
            Record("links", assetId, new Dictionary<string, string?> { ["linkType"] = linkTypeId, ["ids"] = string.Join(",", targetIds) });
            return Task.FromResult<IReadOnlyList<string>>(refused);
        }
    }

    /// <summary>How often the links of an asset were read (for tests).</summary>
    public int LinkReads { get; private set; }

    public Task<IReadOnlyList<string>> GetLinksAsync(string assetId, string linkTypeId, CancellationToken ct)
    {
        lock (_lock)
        {
            Get(assetId);
            LinkReads++;
            return Task.FromResult<IReadOnlyList<string>>(GetLinks(assetId, linkTypeId).ToList());
        }
    }

    /// <summary>Changes the links of an asset as someone would in TOPdesk (for tests).</summary>
    public void EditLinks(string assetId, string linkTypeId, Action<List<string>> edit) { lock (_lock) edit(_typedLinks[(assetId, linkTypeId)]); }

    /// <summary>Test helper: the assets linked to an asset with a link type.</summary>
    public IReadOnlyList<string> GetLinks(string assetId, string linkTypeId) { lock (_lock) return _typedLinks.GetValueOrDefault((assetId, linkTypeId)) ?? []; }

    /// <summary>Test helper: the children linked to an asset (not part of <see cref="ITopdeskClient"/>).</summary>
    public Task<IReadOnlyList<string>> GetLinkedChildrenAsync(string parentId, CancellationToken ct)
    {
        lock (_lock)
            return Task.FromResult<IReadOnlyList<string>>(_links.TryGetValue(parentId, out var c) ? c.OrderBy(x => x).ToList() : []);
    }

    public Task<string> CreateIncidentAsync(TopdeskIncidentRequest request, CancellationToken ct)
    {
        lock (_lock)
        {
            var number = $"I{_time.GetUtcNow():yyMM} {++_nextIncidentNumber:000}";
            Record("incident", number, new Dictionary<string, string?>
            {
                ["briefDescription"] = request.BriefDescription,
                ["request"] = request.Request,
                ["callerEmail"] = request.CallerEmail,
                ["category"] = request.Category,
                ["operatorGroup"] = request.OperatorGroup,
            });
            return Task.FromResult(number);
        }
    }

    // ------------------------------------------------------------------ internals

    private FakeAsset Get(string id) =>
        _assets.TryGetValue(id, out var a) ? a : throw new TopdeskApiException(HttpStatusCode.NotFound, "GET", "/tas/api/assetmgmt/assets/{id}", null);

    private void ValidateFields(string templateId, IReadOnlyDictionary<string, string?> fields)
    {
        var tpl = Templates.First(t => t.Id == templateId);
        var unknown = fields.Keys.Where(k => k != "name" && !tpl.Fields.Any(f => f.Id == k && f.Type != "grid")).ToList();
        if (unknown.Count > 0)
            throw new TopdeskApiException(HttpStatusCode.BadRequest, "POST", "/tas/api/assetmgmt/assets", $"Unknown field(s) for template {tpl.Name}: {string.Join(", ", unknown)}");
        // Like TOPdesk: a dropdown field takes only the ID of one of its options.
        var invalid = fields.Where(kv => kv.Value is not null && tpl.Fields.FirstOrDefault(f => f.Id == kv.Key) is { Options.Count: > 0 } f
                                         && f.Options.All(o => o.Id != kv.Value)).Select(kv => kv.Key).ToList();
        if (invalid.Count > 0)
            throw new TopdeskApiException(HttpStatusCode.BadRequest, "POST", "/tas/api/assetmgmt/assets",
                "{\"errors\":[" + string.Join(",", invalid.Select(k => $"{{\"fieldName\":\"{k}\",\"fieldTitle\":\"{{assetmgmt.overview.column.{k}}}\",\"message\":\"Drop-down-Wert ist ungültig.\"}}")) + "]}");
    }

    private void Record(string kind, string target, IReadOnlyDictionary<string, string?> payload) =>
        _writes.Add(new FakeTopdeskWrite(kind, target, new Dictionary<string, string?>(payload), _time.GetUtcNow()));

    private TopdeskAsset ToAsset(FakeAsset a)
    {
        var tpl = Templates.First(t => t.Id == a.TemplateId);
        // Dropdown values come with the option name, as TOPdesk returns them.
        var options = a.Fields.Where(kv => kv.Value is not null)
            .Select(kv => (kv.Key, Option: tpl.Fields.FirstOrDefault(f => f.Id == kv.Key)?.Options.FirstOrDefault(o => o.Id == kv.Value)))
            .Where(x => x.Option is { Id: not null }).ToDictionary(x => x.Key, x => x.Option!.Value);
        var fields = new Dictionary<string, string?>(a.Fields);
        if (DatesAsTimestamps)
            foreach (var f in tpl.Fields.Where(f => f.Type == "date"))
                if (fields.GetValueOrDefault(f.Id) is { Length: 10 } day) fields[f.Id] = day + "T00:00:00.000+0000";
        return new(a.Id, a.Name, a.TemplateId, tpl.Name, a.Archived ? "archived" : a.Status, a.Archived, fields, a.ModifiedAt)
            { Options = options };
    }

    private void Seed()
    {
        var now = _fleet.Now;
        foreach (var d in _fleet.Devices.Where(d => d.InTopdesk))
        {
            var (templateId, extra) = d.Kind switch
            {
                FakeKind.Notebook => (ComputerTemplateId, new Dictionary<string, string?> { ["form_factor"] = "notebook" }),
                FakeKind.Desktop => (ComputerTemplateId, new Dictionary<string, string?> { ["form_factor"] = "desktop" }),
                FakeKind.Phone => (PhoneTemplateId, new Dictionary<string, string?>()),
                FakeKind.Tablet => (TabletTemplateId, new Dictionary<string, string?>()),
                FakeKind.Hypervisor => (ServerTemplateId, new Dictionary<string, string?> { ["server_type"] = "bare_metal", ["server_role"] = "hypervisor" }),
                FakeKind.VirtualServer => (ServerTemplateId, new Dictionary<string, string?> { ["server_type"] = "virtual", ["server_role"] = "os" }),
                _ => (ServerTemplateId, new Dictionary<string, string?> { ["server_type"] = "bare_metal", ["server_role"] = "os" }),
            };
            var archived = string.Equals(d.TopdeskStatus, "archived", StringComparison.OrdinalIgnoreCase);
            var asset = new FakeAsset(AssetIdFor(d.Index), d.Hostname.ToUpperInvariant(), templateId, d.TopdeskStatus,
                now.AddDays(-(d.Index % 60) - 1)) { Archived = archived };
            asset.Fields["serial"] = d.Serial;
            asset.Fields["hostname"] = d.Hostname;
            asset.Fields["model"] = d.Model;
            asset.Fields["manufacturer"] = d.Manufacturer;
            asset.Fields["os"] = d.OsName;
            asset.Fields["os_version"] = TopFeed.Core.Normalization.OsNormalizer.WindowsVersion(d.OsVersion);
            asset.Fields["primary_user"] = d.User;
            asset.Fields["ignore_dynamic_sync"] = "false";
            asset.Fields["suppress_alerts_until"] = null;
            if (templateId is ComputerTemplateId or ServerTemplateId)
            {
                asset.Fields["cpu"] = string.IsNullOrEmpty(d.Cpu) ? null : d.Cpu;
                asset.Fields["ram_mb"] = d.RamMb > 0 ? d.RamMb.ToString(CultureInfo.InvariantCulture) : null;
            }
            foreach (var (k, v) in extra) asset.Fields[k] = v;
            _assets[asset.Id] = asset;
        }

        // Realistic data-quality gaps (only on normal clients so the FakeFleet scenarios stay intact).
        void Patch(int index, string field, string? value) { if (_assets.TryGetValue(AssetIdFor(index), out var a)) a.Fields[field] = value; }
        foreach (var i in new[] { 10, 11, 12, 20 }) Patch(i, "serial", null);           // serial never entered
        Patch(13, "ignore_dynamic_sync", "true");                                          // excluded from sync by a human
        Patch(14, "model", "EliteBook (Leihgerät Pool 2)");                                // human-edited model
        Patch(15, "suppress_alerts_until", _fleet.Now.AddDays(30).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        Patch(16, "hostname", null);                                                       // hostname missing
        Patch(17, "primary_user", "former.employee@example.ch");                            // stale primary user

        // Hypervisor → VM links for the first half of the VMs; the rest is missing (to be created by TopFeed).
        var vms = _fleet.Devices.Where(d => d.Kind == FakeKind.VirtualServer && d.InTopdesk && d.HostIndex is not null).ToList();
        foreach (var vm in vms.Take(vms.Count / 2))
        {
            var parent = AssetIdFor(vm.HostIndex!.Value);
            if (!_assets.ContainsKey(parent)) continue;
            if (!_links.TryGetValue(parent, out var children)) _links[parent] = children = new(StringComparer.OrdinalIgnoreCase);
            children.Add(AssetIdFor(vm.Index));
        }

        // One existing software asset (created earlier), so update paths can be exercised.
        var swIndex = _fleet.Devices.Count + 1;
        var sw = new FakeAsset(AssetIdFor(swIndex), "Google Chrome 131.0.6778.86", SoftwareTemplateId, "in use", now.AddDays(-20));
        sw.Fields["product"] = "Google Chrome";
        sw.Fields["version"] = "131.0.6778.86";
        sw.Fields["publisher"] = "Google LLC";
        _assets[sw.Id] = sw;
        _nextAssetNumber = swIndex + 1;
        _nextIncidentNumber = 0;
    }

    private static IReadOnlyList<TopdeskTemplate> BuildTemplates()
    {
        static TopdeskTemplateField T(string id, string name, string type = "text", params (string, string)[] options) => new(id, name, type, options);
        TopdeskTemplateField[] common =
        [
            T("serial", "Serial number"), T("hostname", "Hostname"), T("model", "Model"), T("manufacturer", "Manufacturer"),
            T("os", "Operating system"), T("os_version", "OS version"), T("primary_user", "Primary user"),
            T("ignore_dynamic_sync", "TopFeed: ignore dynamic sync", "boolean"),
            T("suppress_alerts_until", "TopFeed: suppress alerts until", "date"),
            T(SourcesGridField, "TopFeed: sources", "grid"),
            T(SoftwareGridField, "TopFeed: installed software", "grid"),
            T(NetworkGridField, "TopFeed: network", "grid"),
            T(DrivesGridField, "TopFeed: drives", "grid"),
            T(AccountsGridField, "TopFeed: local accounts", "grid"),
            T(CardKeyField, "TopFeed: card key"),
            T("state", "State", "dropdown", ("state-active", "Active"), ("state-inactive", "Inactive")),
            T("risk_score", "Risk score", "number"), T("risk_level", "Risk level"), T("zero_trust_score", "Zero Trust score", "number"),
            T("warranty_end", "Warranty end", "date"), T("warranty_service", "Warranty service"),
            T("dns_names", "DNS names"), T("dns_aliases", "DNS aliases"),
        ];
        TopdeskTemplateField[] hardware = [T("cpu", "CPU"), T("ram_mb", "RAM (MB)", "number"), T("system_drive_used", "System drive used (%)", "number"), T("descriptions", "Descriptions")];
        return
        [
            new(ComputerTemplateId, "Computer", [.. common, .. hardware, T("form_factor", "Form factor", "dropdown", ("notebook", "Notebook"), ("desktop", "Desktop"))]),
            new(NotebookTemplateId, "Notebook", [.. common, .. hardware, T("form_factor", "Form factor", "dropdown", ("notebook", "Notebook"), ("desktop", "Desktop"))]),
            new(ServerTemplateId, "Server", [.. common, .. hardware,
                T("server_type", "Server type", "dropdown", ("virtual", "Virtual"), ("bare_metal", "Bare metal")),
                T("server_role", "Server role", "dropdown", ("os", "Operating system"), ("hypervisor", "Hypervisor"))]),
            new(PhoneTemplateId, "Phone", common),
            new(TabletTemplateId, "Tablet", common),
            new(SoftwareTemplateId, "Software",
            [
                T("product", "Product"), T("version", "Version"), T("publisher", "Publisher"),
                T(InstalledOnGridField, "Installed on", "grid"), T(RemovalField, "Delete if not in use", "boolean"), T(CardKeyField, "TopFeed: card key"),
            ]),
        ];
    }

    private sealed class FakeAsset(string id, string name, string templateId, string status, DateTimeOffset modifiedAt)
    {
        public string Id { get; } = id;
        public string Name { get; set; } = name;
        public string TemplateId { get; set; } = templateId;
        public string Status { get; set; } = status;
        public bool Archived { get; set; }
        public DateTimeOffset ModifiedAt { get; set; } = modifiedAt;
        public Dictionary<string, string?> Fields { get; } = new(StringComparer.Ordinal);
    }
}
