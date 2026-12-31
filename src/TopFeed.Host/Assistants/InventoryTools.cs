using System.ComponentModel;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using TopFeed.Core.Alerts;
using TopFeed.Core.Merging;
using TopFeed.Core.Model;
using TopFeed.Core.Reconciliation;
using TopFeed.Host.Components.Layout;
using TopFeed.Host.Components.Shared;
using TopFeed.Infrastructure.Assistants;
using TopFeed.Infrastructure.Explore;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Search;
using TopFeed.Infrastructure.Sync;

namespace TopFeed.Host.Assistants;

/// <summary>One condition of query_inventory.</summary>
public sealed record InventoryFilter(
    [property: Description("Field key from list_fields, for example \"tf.os\" or \"sw.product\".")] string Field,
    [property: Description("Comparison that fits the kind of field, see list_fields. Text: Is, IsNot, Contains, NotContains, StartsWith, Empty, NotEmpty.")] string Op,
    [property: Description("Values as text; one of them has to fit. None for Empty and NotEmpty, a number of days for OlderThanDays, WithinDays and InNextDays.")] string[]? Values = null);

/// <summary>
/// What an AI assistant can ask. Everything reads and nothing writes. Each answer goes through <see cref="AssistantAccess"/>
/// and is picked value by value, so something new in the inventory is not told until someone adds it here.
/// </summary>
[McpServerToolType]
public sealed class InventoryTools(AssistantService assistants, IDbContextFactory<TopFeedDbContext> dbFactory, SettingsStore settings, SyncOrchestrator orchestrator,
    IConfiguration configuration, IHttpContextAccessor http)
{
    /// <summary>Rows in one answer, the characters its rows may have together, and the characters of one value.</summary>
    private const int MaxRows = 200, MaxCharacters = 60_000, MaxText = 500;
    private const string LimitHelp = "Rows in the answer, 1 to 200.", OffsetHelp = "Rows to skip, to read on after \"nextOffset\".";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    // ---------- tools ----------

    [McpServerTool(Name = "search", Title = "Search", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Finds devices, machines without an asset in TOPdesk, software and open alerts by any text: device name, user, serial number, IP or MAC address, product. Every word must be found.")]
    public async Task<string> SearchAsync(
        [Description("What to look for, for example \"anna\", \"10.20.0.4\" or \"7-zip 24\". At least 2 characters.")] string query,
        [Description("Hits per group, 1 to 50.")] int limit = 10,
        CancellationToken cancellationToken = default)
    {
        var words = SearchWord.Parse(query);
        if (words.Count == 0) throw new McpException("The search needs a text of at least 2 characters.");
        limit = Limit(limit, 50);
        var access = await assistants.AccessAsync(ct: cancellationToken);
        var mapping = await settings.MappingAsync(cancellationToken);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var devices = await InventorySearch.DevicesAsync(db, words, mapping, limit, access.SearchIn, cancellationToken);
        var machines = await InventorySearch.MachinesAsync(db, words, limit, access.SearchIn, cancellationToken);
        var software = await InventorySearch.SoftwareAsync(db, words, limit, untracked: false, cancellationToken);
        var alerts = await InventorySearch.AlertsAsync(db, words, limit, Enum.GetNames<AlertType>().Where(access.AlertTitle).ToList(), cancellationToken);
        return Write(new
        {
            devices = Group(devices, d => new { d.Id, d.Name, type = Display.Type(d.DeviceType), d.Archived, activity = ExploreFields.ActivityText(d.Activity), lastSeen = Time(d.LastSeenAt), foundIn = Places(d.Matches), link = Link($"inventory/{d.Id}") }),
            machinesNotInTopdesk = Group(machines, m => new { name = MachineNames(access) ? Text(m.Name) : null, sources = SourceNames(m.Sources), lastSeen = Time(m.LastSeenAt), outOfScope = m.RecordId is null ? (bool?)null : true, foundIn = Places(m.Matches) }),
            software = Group(software, s => new { product = Text(s.Product), publisher = Text(s.Publisher), s.Version, s.Devices, link = Link($"software/{s.Id}") }),
            openAlerts = Group(alerts, a => new { type = Display.AlertType(a.Type), title = Text(a.Title), status = Display.AlertStatus(a.Status), a.DeviceId, lastRaised = Time(a.LastRaisedAt), link = Link($"alerts?id={a.Id}") }),
        });

        static object? Group<T>(SearchHits<T> hits, Func<T, object> row) => hits.Total == 0 ? null : new { hits.Total, items = hits.Items.Select(row).ToList() };
        static Dictionary<string, string?> Places(IEnumerable<SearchMatch> matches) => matches.GroupBy(m => SearchBox.Name(m.In)).ToDictionary(g => g.Key, g => Text(g.First().Value));
    }

    [McpServerTool(Name = "get_device", Title = "Device details", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Everything TopFeed knows about one device: TOPdesk fields, values from the sources, network adapters, drives, open alerts, recent changes and, on request, its software.")]
    public async Task<string> GetDeviceAsync(
        [Description("Name of the asset, or the \"id\" from another tool. A hostname, serial number or address works when it leads to one device only.")] string device,
        [Description("Also list the installed software.")] bool includeSoftware = false,
        CancellationToken cancellationToken = default)
    {
        var ct = cancellationToken;
        var access = await assistants.AccessAsync(ct: ct);
        var data = await assistants.DataAsync(access, ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var d = await FindAsync(db, access, device, ct);
        var asset = data.DevicesById.GetValueOrDefault(d.Id);
        var merged = TopFeed.Sources.Storage.Json.TryRead<Dictionary<string, MergedField>>(d.MergedJson) ?? [];

        var entities = await db.SourceRecords.AsNoTracking().Where(r => r.DeviceId == d.Id && !r.IsDeleted && r.SupersededBy == null)
            .Select(r => new { r.Source, r.LastSeenAt, r.IsDisabled, r.NormalizedJson }).ToListAsync(ct);
        var records = entities.Select(e => (e.LastSeenAt, Record: TopFeed.Sources.Storage.Json.TryRead<SourceRecord>(e.NormalizedJson))).Where(r => r.Record is not null).ToList();
        bool macs = access.Value(AssistantAccess.MacAddresses), ips = access.Value(FieldKeys.IpAddress);
        var adapters = !macs && !ips ? [] : AdapterList.Merge(records.SelectMany(r => r.Record!.Adapters.Select(a => new ReportedAdapter(a, r.Record.Source, r.LastSeenAt)))).Take(50).ToList();

        var alerts = await db.Alerts.AsNoTracking().Where(a => a.DeviceId == d.Id && (a.Status == "open" || a.Status == "acknowledged"))
            .OrderByDescending(a => a.LastRaisedAt).Take(20).ToListAsync(ct);
        var parent = access.Value(FieldKeys.HypervisorHost) ? await db.Relations.AsNoTracking().FirstOrDefaultAsync(r => r.ChildDeviceId == d.Id, ct) : null;
        var host = parent?.ParentDeviceId is { } hostId ? await db.Devices.AsNoTracking().Where(x => x.Id == hostId).Select(x => x.TopdeskName).FirstOrDefaultAsync(ct) : null;
        var machines = access.Value(FieldKeys.HypervisorHost)
            ? await db.Relations.AsNoTracking().Where(r => r.ParentDeviceId == d.Id).Join(db.Devices.AsNoTracking().Where(x => x.TopdeskReadAt != null), r => r.ChildDeviceId, x => x.Id, (r, x) => x.TopdeskName).OrderBy(n => n).ToListAsync(ct)
            : [];
        bool encryption = access.Field(ExploreFields.DrivesEncrypted), used = access.Field(ExploreFields.FullestVolume);
        return Write(new
        {
            d.Id,
            name = d.TopdeskName,
            link = Link($"inventory/{d.Id}"),
            type = Display.Type(d.DeviceType),
            template = asset?.Template,
            status = asset?.Status,
            archived = d.TopdeskArchived,
            activity = ExploreFields.ActivityText(d.ActivityState),
            lastSeen = Time(d.LastSeenAt),
            topdeskReadAt = Time(d.TopdeskReadAt),
            topdeskFields = asset is null ? null : Table(["field", "value"], data.Fields.Where(f => f.Key.StartsWith(ExploreFields.TopdeskPrefix, StringComparison.OrdinalIgnoreCase))
                .Select(f => (f.Name, Value: ExploreEngine.DeviceValue(asset, f.Key))).Where(f => !string.IsNullOrWhiteSpace(f.Value)).OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).Select(f => new[] { f.Name, f.Value })),
            reportedValues = Table(["value", "is", "source"], merged.Where(m => access.Value(m.Key) && !string.IsNullOrWhiteSpace(m.Value.Value))
                .Select(m => (Name: Display.Field(m.Key), Field: m.Value)).OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).Select(m => new[] { m.Name, m.Field.Value, Display.Source(m.Field.Source) })),
            sources = entities.GroupBy(e => e.Source).Select(g => new { source = Display.Source(g.Key), lastSeen = Time(g.Max(e => e.LastSeenAt)), disabled = g.All(e => e.IsDisabled) ? true : (bool?)null }).ToList(),
            networkAdapters = adapters.Count == 0 ? null : adapters.Select(a => new
            {
                description = Text(a.Adapter.Description), mac = macs ? a.Adapter.Mac : null, type = a.Adapter.Type.ToString(), ipAddresses = ips && a.Adapter.IpAddresses is { Count: > 0 } list ? list : null,
            }).ToList(),
            drives = !access.Field(ExploreFields.Drives) || asset is not { Drives.Count: > 0 } ? null : asset.Drives.Select(x => new
            {
                x.Name, x.Model, x.Type, x.SizeGb, encryption = encryption ? x.Encryption : null, usedPercent = used ? x.UsedPercent : null,
                volumes = x.Volumes?.Select(v => new { v.Name, usedPercent = used ? v.UsedPercent : null }).ToList(),
            }).ToList(),
            runsOn = parent is null ? null : new { host, parent.Cluster },
            virtualMachines = machines.Count == 0 ? null : new { total = machines.Count, names = machines.Take(100).ToList() },
            openAlerts = alerts.Count == 0 ? null : alerts.Select(a => Alert(access, a, null)).ToList(),
            recentChanges = await ChangeRowsAsync(Changes(db, access).Where(h => h.DeviceId == d.Id), 0, 10, withDevice: false, ct),
            installedVersions = asset?.Installs.Count,
            software = !includeSoftware || asset is null ? null : Table(["product", "version", "publisher", "reportedBy", "lastReported"],
                asset.Installs.OrderBy(i => i.Product, StringComparer.OrdinalIgnoreCase).Select(i => new[] { i.Product, i.Version, i.Publisher, i.Source, Time(i.LastSeen) })),
        });
    }

    [McpServerTool(Name = "list_fields", Title = "Fields of the inventory", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("The fields that query_inventory can filter, show, group and sort by, with their keys and kinds, and the comparisons that fit each kind.")]
    public async Task<string> ListFieldsAsync(
        [Description("Only fields with this text in their name or key.")] string? search = null,
        CancellationToken cancellationToken = default)
    {
        var data = await assistants.DataAsync(await assistants.AccessAsync(ct: cancellationToken), cancellationToken);
        var fields = data.Fields.Where(f => string.IsNullOrWhiteSpace(search) || f.Name.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase) || f.Key.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        return Write(new
        {
            comparisons = Enum.GetValues<ExploreKind>().Where(k => fields.Any(f => f.Kind == k)).ToDictionary(k => k.ToString(), k => ExploreOps.For(k).Select(o => o.ToString())),
            fields = Table(["key", "name", "kind", "about", "group"], fields.Select(f => new[] { f.Key, f.Name, f.Kind.ToString(), f.Scope == ExploreScope.Software ? "installation" : "device", f.Group })),
        });
    }

    [McpServerTool(Name = "query_inventory", Title = "Query the inventory", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("""
        Filters, lists and counts the assets in TOPdesk and their software. All filters must hold; the values of one filter are alternatives, and * stands for any text.
        Filters on software fields (sw.*) apply to the same installation: product "7-Zip" and version Less "24" finds devices with an old 7-Zip.
        To count, use groupBy: the answer has the number of devices per value. Archived assets are left out unless includeArchived is true.
        """)]
    public async Task<string> QueryInventoryAsync(
        [Description("What a row is: \"devices\", \"software\" (one row per product version, with its number of devices) or \"installations\" (one row per device and product version).")] string view = "devices",
        [Description("Conditions, at most 20.")] InventoryFilter[]? filters = null,
        [Description("Field keys to show in addition to the usual columns, at most 15.")] string[]? columns = null,
        [Description("One or two field keys to count by. The answer then has groups instead of rows.")] string[]? groupBy = null,
        [Description("Key of a shown field to sort by.")] string? sort = null,
        [Description("Sort from high to low.")] bool descending = false,
        [Description("With assets that are archived in TOPdesk.")] bool includeArchived = false,
        [Description(LimitHelp)] int limit = 50,
        [Description(OffsetHelp)] int offset = 0,
        CancellationToken cancellationToken = default)
    {
        if (!Enum.TryParse<ExploreView>(view?.Trim(), true, out var kind) || !Enum.IsDefined(kind) || int.TryParse(view, out _))
            throw new McpException($"There is no view \"{Text(view)}\". Use devices, software or installations.");
        if (filters?.Length > 20) throw new McpException("At most 20 filters.");
        if (columns?.Length > 15) throw new McpException("At most 15 columns.");
        if (groupBy?.Length > 2) throw new McpException("At most two fields to group by.");
        var data = await assistants.DataAsync(await assistants.AccessAsync(ct: cancellationToken), cancellationToken);
        var conditions = (filters ?? []).Select(f => Filter(data, f)).ToList();
        if (!includeArchived && conditions.All(c => c.Field != ExploreFields.Archived)) conditions.Add(new ExploreFilter(ExploreFields.Archived, ExploreOp.Is, ["no"]));
        var query = new ExploreQuery
        {
            View = kind, Filters = conditions, Columns = (columns ?? []).Select(c => Field(data, c).Key).ToList(), GroupBy = (groupBy ?? []).Select(c => Field(data, c).Key).ToList(),
            Sort = string.IsNullOrWhiteSpace(sort) ? null : sort.Trim().Equals(ExploreFields.Devices, StringComparison.OrdinalIgnoreCase) ? ExploreFields.Devices : Field(data, sort).Key, Descending = descending,
        };
        var result = ExploreEngine.Run(data, query, DateTimeOffset.UtcNow);
        var topdeskReadAt = Time(data.TopdeskReadAt);
        if (result.GroupColumns.Count > 0)
            return Write(new { topdeskReadAt, result.Devices, groups = Table([.. result.GroupColumns.Select(c => c.Name), "Devices"], result.Groups.Select(g => (string?[])[.. g.Keys, g.Devices.ToString(CultureInfo.InvariantCulture)]), offset, limit, result.Groups.Count) });
        if (query.Sort is not null && result.Columns.All(c => c.Key != query.Sort)) throw new McpException($"The answer has no column \"{query.Sort}\" to sort by. Add it to columns.");
        return Write(new { topdeskReadAt, result.Devices, rows = Table(result.Columns.Select(c => c.Name).ToArray(), result.Rows.Select(r => r.Cells.ToArray<string?>()), offset, limit, result.Rows.Count) });
    }

    [McpServerTool(Name = "list_alerts", Title = "Alerts", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Problems TopFeed found: devices without a security agent, inactive devices, devices missing in TOPdesk, failing integrations and so on. The newest first, with the number of alerts per type.")]
    public async Task<string> ListAlertsAsync(
        [Description("\"current\" (open and acknowledged), \"open\", \"acknowledged\", \"muted\", \"resolved\" or \"all\".")] string status = "current",
        [Description("Only this type, for example \"AgentGap\". The answer without a type names the types there are.")] string? type = null,
        [Description("Only alerts about this device: its name or id.")] string? device = null,
        [Description(LimitHelp)] int limit = 50,
        [Description(OffsetHelp)] int offset = 0,
        CancellationToken cancellationToken = default)
    {
        var ct = cancellationToken;
        var access = await assistants.AccessAsync(ct: ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        string[]? statuses = status?.Trim().ToLowerInvariant() switch
        {
            null or "" or "current" => ["open", "acknowledged"], "open" => ["open"], "acknowledged" => ["acknowledged"], "muted" or "suppressed" => ["suppressed"], "resolved" => ["resolved"], "all" => null,
            _ => throw new McpException($"There is no status \"{Text(status)}\". Use current, open, acknowledged, muted, resolved or all."),
        };
        var alerts = db.Alerts.AsNoTracking().AsQueryable();
        if (statuses is not null) alerts = alerts.Where(a => statuses.Contains(a.Status));
        if (!string.IsNullOrWhiteSpace(type))
        {
            var known = Enum.GetValues<AlertType>().Where(t => t.ToString().Equals(type.Trim(), StringComparison.OrdinalIgnoreCase) || Display.AlertType(t).Equals(type.Trim(), StringComparison.OrdinalIgnoreCase)).Select(t => t.ToString()).FirstOrDefault()
                ?? throw new McpException($"There is no alert type \"{Text(type)}\". Types: {string.Join(", ", Enum.GetNames<AlertType>())}.");
            alerts = alerts.Where(a => a.Type == known);
        }
        if (!string.IsNullOrWhiteSpace(device))
        {
            var id = (await FindAsync(db, access, device, ct)).Id;
            alerts = alerts.Where(a => a.DeviceId == id);
        }
        (limit, offset) = (Limit(limit), Offset(offset));
        var types = await alerts.GroupBy(a => a.Type).Select(g => new { Type = g.Key, Count = g.Count() }).OrderByDescending(g => g.Count).ToListAsync(ct);
        var page = await alerts.OrderByDescending(a => a.LastRaisedAt).ThenBy(a => a.Id).Skip(offset).Take(limit)
            .GroupJoin(db.Devices.AsNoTracking(), a => a.DeviceId, d => d.Id, (a, ds) => new { a, ds }).SelectMany(x => x.ds.DefaultIfEmpty(), (x, d) => new { Alert = x.a, Device = d == null ? null : d.TopdeskName })
            .ToListAsync(ct);
        var total = types.Sum(t => t.Count);
        return Write(new
        {
            total,
            types = types.Select(t => new { t.Type, name = Display.AlertType(t.Type), t.Count }).ToList(),
            alerts = page.OrderByDescending(a => a.Alert.LastRaisedAt).ThenBy(a => a.Alert.Id).Select(a => Alert(access, a.Alert, a.Device)).ToList(),
            nextOffset = offset + page.Count < total && page.Count > 0 ? offset + page.Count : (int?)null,
        });
    }

    [McpServerTool(Name = "list_changes", Title = "Changes on devices", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Values that changed on devices, the newest first: for example another primary user, operating system version or IP address. First values are left out.")]
    public async Task<string> ListChangesAsync(
        [Description("Only changes of this device: its name or id.")] string? device = null,
        [Description("Only changes of this value, for example \"primary_user\" or \"Primary user\".")] string? field = null,
        [Description("How many days back, 1 to 365.")] int days = 7,
        [Description(LimitHelp)] int limit = 50,
        [Description(OffsetHelp)] int offset = 0,
        CancellationToken cancellationToken = default)
    {
        var ct = cancellationToken;
        var access = await assistants.AccessAsync(ct: ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var from = DateTimeOffset.UtcNow.AddDays(-Math.Clamp(days, 1, 365));
        var changes = Changes(db, access).Where(h => h.At >= from);
        if (!string.IsNullOrWhiteSpace(field))
        {
            var known = Display.AllFieldKeysWithCustom.Where(access.Value).ToList();
            var key = known.FirstOrDefault(k => k.Equals(field.Trim(), StringComparison.OrdinalIgnoreCase)) ?? known.FirstOrDefault(k => Display.Field(k).Equals(field.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new McpException($"There is no value \"{Text(field)}\", or it is kept back. Values: {string.Join(", ", known)}.");
            changes = changes.Where(h => h.FieldKey == key);
        }
        if (!string.IsNullOrWhiteSpace(device))
        {
            var id = (await FindAsync(db, access, device, ct)).Id;
            changes = changes.Where(h => h.DeviceId == id);
        }
        return Write(new { since = Time(from), changes = await ChangeRowsAsync(changes, Offset(offset), Limit(limit), withDevice: true, ct) });
    }

    [McpServerTool(Name = "list_machines_not_in_topdesk", Title = "Machines not in TOPdesk", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Machines that a source reports and that have no asset in TOPdesk, the ones seen last first.")]
    public async Task<string> ListMachinesNotInTopdeskAsync(
        [Description("Only machines this source reports, for example \"Intune\".")] string? source = null,
        [Description(LimitHelp)] int limit = 50,
        [Description(OffsetHelp)] int offset = 0,
        CancellationToken cancellationToken = default)
    {
        var ct = cancellationToken;
        var access = await assistants.AccessAsync(ct: ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var clusters = await db.UnknownClusters.AsNoTracking().Where(c => !c.Resolved).OrderByDescending(c => c.LastSeenAt).ThenBy(c => c.Id).ToListAsync(ct);
        if (!string.IsNullOrWhiteSpace(source))
        {
            var kind = Enum.GetValues<SourceKind>().Where(k => k.ToString().Equals(source.Trim(), StringComparison.OrdinalIgnoreCase) || Display.Source(k).Equals(source.Trim(), StringComparison.OrdinalIgnoreCase)).Select(k => k.ToString()).FirstOrDefault()
                ?? throw new McpException($"There is no source \"{Text(source)}\". Sources: {string.Join(", ", Enum.GetValues<SourceKind>().Select(k => Display.Source(k)))}.");
            clusters = clusters.Where(c => c.Sources.Split(", ").Contains(kind)).ToList();
        }
        var columns = new List<(string Name, Func<UnknownClusterEntity, string?> Value)>();
        if (MachineNames(access)) columns.Add(("name", c => c.Hostname ?? VmNames.Of(c)));
        if (access.Value(FieldKeys.Serial)) columns.Add(("serial", c => c.Serial));
        columns.AddRange([("sources", c => SourceNames(c.Sources)), ("firstSeen", c => Time(c.FirstSeenAt)), ("lastSeen", c => Time(c.LastSeenAt))]);
        return Write(new { machines = Table(columns.Select(c => c.Name).ToArray(), clusters.Select(c => columns.Select(x => x.Value(c)).ToArray()), offset, limit, clusters.Count), link = Link("inventory/review") });
    }

    [McpServerTool(Name = "get_status", Title = "Status of TopFeed", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("How fresh the inventory is and whether all sources work: the last sync, every integration with its health, and the number of devices and open alerts.")]
    public async Task<string> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        var ct = cancellationToken;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var run = await db.SyncRuns.AsNoTracking().OrderByDescending(r => r.StartedAt).FirstOrDefaultAsync(ct);
        var minutes = configuration.GetValue("Scheduler:IntervalMinutes", 15);
        var integrations = await db.Integrations.AsNoTracking().Where(i => i.Enabled).OrderBy(i => i.Name).ToListAsync(ct);
        var devices = db.Devices.AsNoTracking().Where(d => d.TopdeskReadAt != null);
        return Write(new
        {
            now = Time(now),
            timeZone = TimeZoneInfo.Local.Id,
            topdeskReadAt = Time(await devices.MaxAsync(d => d.TopdeskReadAt, ct)),
            syncRunning = orchestrator.IsRunning,
            lastSync = run is null ? null : new { started = Time(run.StartedAt), finished = Time(run.FinishedAt), run.Status, run.DryRun },
            integrations = integrations.Select(i => new { i.Name, i.Type, health = IntegrationHealth.Of(i, minutes, now), lastSuccess = Time(i.LastSuccessAt), records = i.LastRecordCount, failedRunsInARow = i.ConsecutiveFailures == 0 ? (int?)null : i.ConsecutiveFailures }).ToList(),
            devices = await devices.CountAsync(d => !d.TopdeskArchived, ct),
            archivedDevices = await devices.CountAsync(d => d.TopdeskArchived, ct),
            machinesNotInTopdesk = await db.UnknownClusters.CountAsync(c => !c.Resolved, ct),
            openAlerts = await db.Alerts.CountAsync(a => a.Status == "open", ct),
        });
    }

    // ---------- shared parts ----------

    /// <summary>The device someone names. Only by values an assistant may read, or the answer would confirm the others.</summary>
    private async Task<DeviceEntity> FindAsync(TopFeedDbContext db, AssistantAccess access, string device, CancellationToken ct)
    {
        var text = device?.Trim() ?? "";
        var known = db.Devices.AsNoTracking().Where(d => d.TopdeskReadAt != null);
        if (Guid.TryParse(text, out var id) && await known.FirstOrDefaultAsync(d => d.Id == id, ct) is { } byId) return byId;
        if (text.Length is 0 or > 200) throw new McpException("Name a device: its name or its id.");
        var lower = text.ToLowerInvariant();
        var named = await known.Where(d => d.TopdeskName.ToLower() == lower).OrderBy(d => d.TopdeskArchived).Take(2).ToListAsync(ct);
        if (named.Count == 1 || named.Count > 1 && !named[0].TopdeskArchived && named[1].TopdeskArchived) return named[0];
        var hits = await InventorySearch.DevicesAsync(db, SearchWord.Parse(text), await settings.MappingAsync(ct), 10, access.SearchIn, ct);
        // The whole value counts more than a part of it: "NB-10" is not NB-101.
        var exact = hits.Items.Where(h => h.Matches.Any(m => m.Value.Equals(text, StringComparison.OrdinalIgnoreCase))).ToList();
        var one = exact.Count == 1 ? exact[0] : hits.Total == 1 ? hits.Items[0] : null;
        if (one is not null && await known.FirstOrDefaultAsync(d => d.Id == one.Id, ct) is { } found) return found;
        throw new McpException(hits.Total == 0
            ? $"No device in TOPdesk is found with \"{Text(text)}\". Machines without an asset are in list_machines_not_in_topdesk."
            : $"\"{Text(text)}\" leads to {hits.Total} devices. Use the id of one: {string.Join(", ", hits.Items.Select(h => $"{h.Name} ({h.Id})"))}{(hits.Total > hits.Items.Count ? ", ..." : "")}.");
    }

    private object Alert(AssistantAccess access, AlertEntity a, string? device) => new
    {
        type = Display.AlertType(a.Type), title = access.AlertTitle(a.Type) ? Text(a.Title) : null, details = access.AlertDetails(a.Type) ? Text(a.Details) : null, status = Display.AlertStatus(a.Status), device,
        firstRaised = Time(a.FirstRaisedAt), lastRaised = Time(a.LastRaisedAt), resolved = Time(a.ResolvedAt), link = Link($"alerts?id={a.Id}"),
    };

    /// <summary>The history of the values an assistant may read. A first value is no change.</summary>
    private static IQueryable<DeviceFieldHistoryEntity> Changes(TopFeedDbContext db, AssistantAccess access)
    {
        var keys = Display.AllFieldKeysWithCustom.Where(access.Value).ToList();
        return db.FieldHistory.AsNoTracking().Where(h => h.OldValue != null && h.OldValue != "" && keys.Contains(h.FieldKey) && db.Devices.Any(d => d.Id == h.DeviceId && d.TopdeskReadAt != null));
    }

    private static async Task<object?> ChangeRowsAsync(IQueryable<DeviceFieldHistoryEntity> changes, int offset, int limit, bool withDevice, CancellationToken ct)
    {
        var total = await changes.CountAsync(ct);
        if (total == 0 && !withDevice) return null;
        var rows = await changes.OrderByDescending(h => h.At).ThenByDescending(h => h.Id).Skip(offset).Take(limit)
            .Select(h => new { h.At, h.DeviceId, h.FieldKey, h.OldValue, h.NewValue, h.Source }).ToListAsync(ct);
        return new TableOf(withDevice ? ["at", "deviceId", "value", "before", "after", "source"] : ["at", "value", "before", "after", "source"],
            rows.Select(h => (string?[])(withDevice ? [Time(h.At), h.DeviceId.ToString(), Display.Field(h.FieldKey), Text(h.OldValue), Text(h.NewValue), SourceNames(h.Source)] : [Time(h.At), Display.Field(h.FieldKey), Text(h.OldValue), Text(h.NewValue), SourceNames(h.Source)])).ToList(),
            total, offset + rows.Count < total && rows.Count > 0 ? offset + rows.Count : null);
    }

    private static ExploreField Field(ExploreSnapshot data, string? name)
    {
        var text = name?.Trim() ?? "";
        if (data.FieldsByKey.TryGetValue(text, out var field)) return field;
        var named = data.Fields.Where(f => f.Name.Equals(text, StringComparison.OrdinalIgnoreCase)).ToList();
        if (named.Count == 1) return named[0];
        var near = named.Count > 1 ? named : data.Fields.Where(f => text.Length > 1 && (f.Name.Contains(text, StringComparison.OrdinalIgnoreCase) || f.Key.Contains(text, StringComparison.OrdinalIgnoreCase))).Take(10).ToList();
        throw new McpException($"There is no field \"{Text(text)}\", or it is kept back. {(near.Count == 0 ? "list_fields names the fields." : $"Similar: {string.Join(", ", near.Select(f => $"{f.Key} ({f.Name})"))}.")}");
    }

    private static ExploreFilter Filter(ExploreSnapshot data, InventoryFilter? filter)
    {
        var field = Field(data, filter?.Field);
        var allowed = ExploreOps.For(field.Kind);
        var name = filter!.Op?.Replace("_", "").Trim();
        if (!allowed.Any(o => o.ToString().Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new McpException($"\"{Text(filter.Op)}\" does not fit {field.Key}, which is of the kind {field.Kind}. Use {string.Join(", ", allowed)}.");
        var op = allowed.First(o => o.ToString().Equals(name, StringComparison.OrdinalIgnoreCase));
        var values = (filter.Values ?? []).Select(v => v?.Trim() ?? "").Where(v => v.Length > 0).ToList();
        if (!ExploreOps.NeedsValues(op)) return new ExploreFilter(field.Key, op, []);
        // A filter without a usable value would let everything through, and the answer would be wrong without a word.
        if (values.Count == 0) throw new McpException($"The filter on {field.Key} needs a value.");
        if (values.Count > 100 || values.Any(v => v.Length > 200)) throw new McpException("At most 100 values per filter, each with at most 200 characters.");
        var single = ExploreOps.CountsDays(op) || op is ExploreOp.Less or ExploreOp.LessOrEqual or ExploreOp.Greater or ExploreOp.GreaterOrEqual;
        if (single && values.Count > 1) throw new McpException($"{op} on {field.Key} takes one value.");
        if (ExploreOps.CountsDays(op) && (!int.TryParse(values[0], NumberStyles.None, CultureInfo.InvariantCulture, out var days) || days > 36_500)) throw new McpException($"{op} on {field.Key} needs a number of days, for example \"30\".");
        if (single && !ExploreOps.CountsDays(op) && field.Kind == ExploreKind.Date && !DateTime.TryParseExact(values[0], ["yyyy-MM-dd", "yyyy-MM-dd HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            throw new McpException($"{op} on {field.Key} needs a date such as \"2026-01-31\".");
        if (single && field.Kind == ExploreKind.Number && !double.TryParse(values[0], NumberStyles.Float, CultureInfo.InvariantCulture, out _)) throw new McpException($"{op} on {field.Key} needs a number.");
        if (field.Kind == ExploreKind.Bool && values.Any(v => v.ToLowerInvariant() is not ("yes" or "no" or "true" or "false"))) throw new McpException($"{field.Key} is \"yes\" or \"no\".");
        return new ExploreFilter(field.Key, op, values);
    }

    /// <summary>Rows without repeating the names of the columns. It ends early when the text gets too long; the rest follows with nextOffset.</summary>
    private sealed record TableOf(IReadOnlyList<string> Columns, IReadOnlyList<string?[]> Rows, int Total, int? NextOffset);

    private static TableOf Table(string[] columns, IEnumerable<string?[]> rows)
    {
        var all = rows.ToList();
        return Table(columns, all, 0, int.MaxValue, all.Count);
    }

    private static TableOf Table(string[] columns, IEnumerable<string?[]> rows, int offset, int limit, int total)
    {
        offset = Offset(offset);
        var page = new List<string?[]>();
        var size = 0;
        foreach (var row in rows.Skip(offset).Take(limit == int.MaxValue ? 1000 : Limit(limit)))
        {
            var cells = row.Select(Text).ToArray();
            size += cells.Sum(c => (c?.Length ?? 0) + 3);
            if (size > MaxCharacters && page.Count > 0) break;
            page.Add(cells);
        }
        return new TableOf(columns, page, total, offset + page.Count < total && page.Count > 0 ? offset + page.Count : null);
    }

    private static bool MachineNames(AssistantAccess access) => access.Value(FieldKeys.Hostname) && access.Value(FieldKeys.VmName);
    private static int Limit(int limit, int max = MaxRows) => Math.Clamp(limit, 1, max);
    private static int Offset(int offset) => Math.Max(0, offset);
    private static string SourceNames(string? sources) => string.Join(", ", (sources ?? "").Split([','], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(s => Display.Source(s)));
    private static string? Time(DateTimeOffset? at) => at?.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    private static string? Text(string? value) => value is null || value.Length <= MaxText ? value : value[..(char.IsHighSurrogate(value[MaxText - 1]) ? MaxText - 1 : MaxText)] + "… (cut)";
    private string? Link(string path) => http.HttpContext?.Request is { } r ? $"{r.Scheme}://{r.Host}{r.PathBase}/{path}" : null;
    private static string Write(object answer) => JsonSerializer.Serialize(answer, Json);
}
