using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using TopFeed.Core.Alerts;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Explore;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;

namespace TopFeed.Infrastructure.Reporting;

/// <summary>Display names of codes, from the user interface.</summary>
public sealed record ReportingNames(Func<string?, string> Source, Func<string?, string> Field, Func<string?, string> AlertType, Func<string?, string> AlertStatus);

/// <summary>What the tables are made of at one moment.</summary>
public sealed record ReportingInput(ExploreSnapshot Data, ReportingConfig Config, IReadOnlyList<ExploreSavedView> Views, TopdeskMappingConfig Mapping,
    IDbContextFactory<TopFeedDbContext> Db, ReportingNames Names);

/// <summary>
/// The tables of the feed. Devices, installations, software and saved views come from the data of the Explore page
/// (TOPdesk as last read); sources, alerts, changes and trends are read from the database in parts.
/// </summary>
public static class ReportingTables
{
    /// <summary>Rows read from the database at once.</summary>
    internal const int BatchSize = 5000;

    private sealed record DeviceColumn(string Key, ReportColumn Column, Func<ExploreDevice, object?> Value);
    private sealed record InstallColumn(string Key, ReportColumn Column, Func<ExploreInstall, object?> Value);

    private static readonly IReadOnlyList<DeviceColumn> DeviceColumns =
    [
        new("", new("DeviceId", ReportType.Text, "Identifies the device in all tables"), d => Id(d.Id)),
        new("", new("TopdeskId", ReportType.Text, "ID of the asset in TOPdesk"), d => d.AssetId),
        new(ExploreFields.AssetId, new("AssetId", ReportType.Text, "Asset-ID in TOPdesk (the name of the asset)"), d => d.Name),
        new(ExploreFields.Template, new("Template", ReportType.Text, "TOPdesk template of the asset"), d => d.Template),
        new(ExploreFields.Status, new("Status", ReportType.Text, "Status of the asset in TOPdesk"), d => d.Status),
        new(ExploreFields.Archived, new("Archived", ReportType.Bool, "The asset is archived in TOPdesk"), d => d.Archived),
        new(ExploreFields.LastSeen, new("LastSeen", ReportType.Time, "When a source last saw the device"), d => Local(d.LastSeen)),
        new(ExploreFields.Activity, new("Activity", ReportType.Text, "Active, Inactive or No source: whether the sources still see the device"), d => ExploreFields.ActivityText(d.Activity)),
        new(ExploreFields.Sources, new("Sources", ReportType.Text, "The sources that report the device"), d => string.Join(", ", d.Sources)),
        new(ExploreFields.SoftwareCount, new("InstalledVersions", ReportType.Whole, "Number of installed software versions"), d => (long)d.Installs.Count),
        new(ExploreFields.Drives, new("Drives", ReportType.Text, "Drives with type and size"), d => ExploreEngine.DeviceValue(d, ExploreFields.Drives)),
        new(ExploreFields.DriveCount, new("DriveCount", ReportType.Whole, "Number of drives, empty when none are reported"), d => d.Drives.Count == 0 ? null : (long)d.Drives.Count),
        new(ExploreFields.FullestVolume, new("FullestVolumePercent", ReportType.Number, "How full the fullest volume is, in percent"),
            d => ReportValue.Parse(ExploreEngine.DeviceValue(d, ExploreFields.FullestVolume), ReportType.Number)),
        new(ExploreFields.SystemDriveUsed, new("SystemDrivePercent", ReportType.Number, "How full the drive with the operating system is, in percent"),
            d => ReportValue.Parse(ExploreEngine.DeviceValue(d, ExploreFields.SystemDriveUsed), ReportType.Number)),
        new(ExploreFields.DrivesEncrypted, new("DrivesEncrypted", ReportType.Text, "Encryption of the drives"), d => ExploreEngine.DeviceValue(d, ExploreFields.DrivesEncrypted)),
    ];

    private static readonly IReadOnlyList<DeviceColumn> AccessColumns = ExploreFields.BuiltIn
        .Where(f => f.Key.StartsWith(ExploreFields.AccessPrefix, StringComparison.Ordinal))
        .Select(f =>
        {
            var type = ReportingNaming.TypeOf(f.Kind);
            var name = f.Key[ExploreFields.AccessPrefix.Length..];
            return new DeviceColumn(f.Key, new("access_" + (name == ExploreFields.AccessAccountNames ? "account_names" : name), type, f.Name + " (push agent)"),
                d => ReportValue.Parse(ExploreEngine.DeviceValue(d, f.Key), type));
        }).ToList();

    private static readonly IReadOnlyList<InstallColumn> InstallColumns =
    [
        new(ExploreFields.Product, new("Product", ReportType.Text, "Software product"), i => i.Product),
        new(ExploreFields.Version, new("Version", ReportType.Text, "Version as text, because 24.10 is not a number"), i => i.Version),
        new(ExploreFields.Publisher, new("Publisher", ReportType.Text, "Publisher"), i => i.Publisher),
        new(ExploreFields.InstallSource, new("ReportedBy", ReportType.Text, "Source that reports the installation"), i => i.Source),
        new(ExploreFields.InstallSeen, new("LastReported", ReportType.Time, "When the installation was last reported"), i => Local(i.LastSeen)),
        new(ExploreFields.InstallState, new("InstallStatus", ReportType.Text, "Installed, or No longer reported while it waits to be removed"), i => ExploreEngine.InstallValue(i, ExploreFields.InstallState)),
        new(ExploreFields.InstallMissing, new("NotReportedSince", ReportType.Time, "Since when the installation is missing from the reports"), i => Local(i.MissingSince)),
    ];

    private static readonly ReportColumn SoftwareList = new("InstalledSoftware", ReportType.Text, "Products installed on the device");
    private static readonly ReportColumn DeviceCount = new("Devices", ReportType.Whole, "Number of devices");
    private static readonly ReportColumn RowNumber = new("Row", ReportType.Whole, "Number of the row, in the order of the view");

    /// <summary>Column names no TOPdesk field can have: they already mean something, in this table or in a view.</summary>
    public static IReadOnlySet<string> Reserved { get; } = DeviceColumns.Concat(AccessColumns).Select(c => c.Column.Name).Concat(InstallColumns.Select(c => c.Column.Name))
        .Concat(["SoftwareId", SoftwareList.Name, DeviceCount.Name, RowNumber.Name]).ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<ReportTable> Build(ReportingInput input, DateTimeOffset now)
    {
        input = input with { Data = WithAllFields(input.Data, input.Config) };
        var data = input.Data;
        var devices = data.Devices.OrderBy(d => Id(d.Id), StringComparer.Ordinal).ToList();
        var columns = DeviceColumns.Concat(input.Config.IncludeAccess ? AccessColumns : [])
            .Concat(input.Config.Fields.Where(f => f.Published).Select(Field)).ToList();
        var tables = new List<ReportTable>
        {
            new("Devices", "Devices", "One row per TOPdesk asset, with its TOPdesk fields", 1, columns.Select(c => c.Column).ToList(),
                (after, _) => From(devices.Where(d => After(Id(d.Id), after)).Select(d => columns.Select(c => c.Value(d)).ToArray()))),
            Installations(devices),
            Software(data),
            Sources(input),
            Alerts(input),
            Changes(input),
            Trends(input),
            SoftwareTrends(input),
        };
        tables.AddRange(input.Views.OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase).Select(v => View(input, v, columns, now)).OfType<ReportTable>());
        tables.Add(new ReportTable("Info", "Info", "How recent the data is (one row)", 1,
            [
                new("InfoId", ReportType.Whole, "Always 1"), new("TopdeskReadAt", ReportType.Time, "When TopFeed last read the assets from TOPdesk"),
                new("LoadedAt", ReportType.Time, "When this data was put together"),
            ],
            (after, _) => From(after is null ? [[1L, Local(data.TopdeskReadAt), Local(data.LoadedAt)]] : [])));
        return tables;
    }

    /// <summary>
    /// The data with every published field known, also one no asset has a value for at the moment: a saved view leaves a
    /// filter on an unknown field out, and would then show all devices instead of none.
    /// </summary>
    private static ExploreSnapshot WithAllFields(ExploreSnapshot data, ReportingConfig config)
    {
        var missing = config.Fields.Where(f => f.Published && !data.FieldsByKey.ContainsKey(ExploreFields.TopdeskPrefix + f.Id))
            .Select(f => new ExploreField(ExploreFields.TopdeskPrefix + f.Id, f.Name, ExploreScope.Device, ExploreKind.Text, "TOPdesk fields")).ToList();
        return missing.Count == 0 ? data
            : new ExploreSnapshot { Devices = data.Devices, Fields = [.. data.Fields, .. missing], TopdeskReadAt = data.TopdeskReadAt, LoadedAt = data.LoadedAt };
    }

    private static DeviceColumn Field(ReportingField f)
    {
        var type = f.Type!.Value;
        return new DeviceColumn(ExploreFields.TopdeskPrefix + f.Id, new ReportColumn(f.Column, type, $"{f.Name} (TOPdesk)"),
            type == ReportType.Time
                ? d => d.Dates.TryGetValue(f.Id, out var at) ? at : ReportValue.Time(d.Fields.GetValueOrDefault(f.Id))
                : d => ReportValue.Parse(d.Fields.GetValueOrDefault(f.Id), type));
    }

    private static ReportTable Installations(List<ExploreDevice> devices)
    {
        List<ReportColumn> columns =
        [
            new("DeviceId", ReportType.Text, "The device, see Devices"), new("SoftwareId", ReportType.Text, "The software version, see Software"),
            new("AssetId", ReportType.Text, "Asset-ID of the device in TOPdesk"), new("Archived", ReportType.Bool, "The device is archived in TOPdesk"),
            .. InstallColumns.Select(c => c.Column),
        ];
        return new ReportTable("Installations", "Installations", "One row per device and installed software version", 2, columns, (after, _) => From(
            from d in devices
            let id = Id(d.Id)
            where after is null || string.CompareOrdinal(id, (string)after[0]!) >= 0
            from i in d.Installs.Select(i => (Id: Id(i.VersionId), Install: i)).OrderBy(i => i.Id, StringComparer.Ordinal)
            where after is null || id != (string)after[0]! || string.CompareOrdinal(i.Id, (string)after[1]!) > 0
            select (object?[])[id, i.Id, d.Name, d.Archived, .. InstallColumns.Select(c => c.Value(i.Install))]));
    }

    private static ReportTable Software(ExploreSnapshot data) =>
        new("Software", "Software", "One row per product and version, with the number of devices", 1,
            [
                new("SoftwareId", ReportType.Text, "Identifies the software version in all tables"), .. InstallColumns.Take(3).Select(c => c.Column),
                DeviceCount with { Description = "Number of devices with this version, without archived ones" },
            ],
            (after, _) => From(data.Devices.SelectMany(d => d.Installs.Select(i => (Device: d, Install: i))).GroupBy(x => x.Install.VersionId)
                .Select(g => (Id: Id(g.Key), g.First().Install, Count: g.LongCount(x => !x.Device.Archived)))
                .Where(x => After(x.Id, after)).OrderBy(x => x.Id, StringComparer.Ordinal)
                .Select(x => new object?[] { x.Id, x.Install.Product, x.Install.Version, x.Install.Publisher, x.Count })));

    /// <summary>A value of the sources goes to a TOPdesk field that an admin took out of the feed.</summary>
    private static bool SwitchedOff(ReportingInput input, string fieldKey) => input.Mapping.HardwareTemplates.SelectMany(t => t.Fields)
        .Any(m => m.FieldKey == fieldKey && input.Config.Fields.Any(f => f.Off && string.Equals(f.Id, m.TopdeskFieldId, StringComparison.OrdinalIgnoreCase)));

    /// <summary>The table without some of its columns, none of them part of the key.</summary>
    private static ReportTable Without(ReportTable table, IReadOnlyCollection<string> names)
    {
        if (names.Count == 0) return table;
        var kept = Enumerable.Range(0, table.Columns.Count).Where(i => !names.Contains(table.Columns[i].Name)).ToArray();
        return table with { Columns = kept.Select(i => table.Columns[i]).ToList(), Rows = Kept };

        async IAsyncEnumerable<object?[]> Kept(object?[]? after, [EnumeratorCancellation] CancellationToken ct)
        {
            await foreach (var row in table.Rows(after, ct)) yield return kept.Select(i => row[i]).ToArray();
        }
    }

    private static ReportTable Sources(ReportingInput input) => Without(
        new("Sources", "Sources", "One row per device and record of a source: which sources know the device", 1,
            [
                new("SourceId", ReportType.Text, "Identifies the record"), new("DeviceId", ReportType.Text, "The device, see Devices"),
                new("AssetId", ReportType.Text, "Asset-ID of the device in TOPdesk"), new("Source", ReportType.Text, "Kind of source, for example Intune"),
                new("Integration", ReportType.Text, "Name of the integration in TopFeed"), new("HostName", ReportType.Text, "Name the source reports"),
                new("SerialNumber", ReportType.Text, "Serial number the source reports"), new("FirstSeen", ReportType.Time, "When TopFeed first got the record"),
                new("LastSeen", ReportType.Time, "When the source last saw the device"), new("Disabled", ReportType.Bool, "The source reports the device as disabled or retired"),
            ],
            (after, ct) => Batches<Guid>(after, k => GuidKey(k[0]!), input.Db, async (db, last, ct2) =>
            {
                var names = await db.Integrations.AsNoTracking().ToDictionaryAsync(i => i.Id, i => i.Name, ct2);
                var rows = await (from r in Linked(db)
                                  join d in InTopdesk(db) on r.DeviceId equals d.Id
                                  where last == null || r.Id > last
                                  orderby r.Id
                                  select new { r.Id, DeviceId = d.Id, d.TopdeskName, r.Source, r.IntegrationId, r.Hostname, r.Serial, r.FirstSeenAt, r.LastSeenAt, r.IsDisabled })
                    .Take(BatchSize).ToListAsync(ct2);
                return rows.Select(r => (r.Id, new object?[]
                {
                    Id(r.Id), Id(r.DeviceId), r.TopdeskName, input.Names.Source(r.Source), names.GetValueOrDefault(r.IntegrationId) ?? r.IntegrationId, r.Hostname, r.Serial,
                    Local(r.FirstSeenAt), Local(r.LastSeenAt), r.IsDisabled,
                })).ToList();
            }, ct))
        {
            Counter = Counted(input, db => from r in Linked(db) join d in InTopdesk(db) on r.DeviceId equals d.Id select r.Id),
        }, new[] { ("HostName", FieldKeys.Hostname), ("SerialNumber", FieldKeys.Serial) }.Where(c => SwitchedOff(input, c.Item2)).Select(c => c.Item1).ToList());

    private static IQueryable<SourceRecordEntity> Linked(TopFeedDbContext db) => db.SourceRecords.AsNoTracking().Where(r => !r.IsDeleted && r.SupersededBy == null);

    private static IQueryable<DeviceEntity> InTopdesk(TopFeedDbContext db) => db.Devices.AsNoTracking().Where(d => d.TopdeskReadAt != null);

    private static Func<CancellationToken, Task<int>> Counted<T>(ReportingInput input, Func<TopFeedDbContext, IQueryable<T>> rows) => async ct =>
    {
        await using var db = await input.Db.CreateDbContextAsync(ct);
        return await rows(db).CountAsync(ct);
    };

    private static ReportTable Alerts(ReportingInput input)
    {
        // The titles of these alerts hold values of fields. With a field switched off, the kind of alert has to do.
        var hidden = input.Config.Fields.Any(f => f.Off) ? new HashSet<string> { nameof(AlertType.ValueNotWritten), nameof(AlertType.DuplicateSerial) } : [];
        // These name a record of a source by its host name, else by the name of the virtual machine or the serial number.
        if (SwitchedOff(input, FieldKeys.Hostname) || SwitchedOff(input, FieldKeys.VmName) || SwitchedOff(input, FieldKeys.Serial))
            hidden.UnionWith([nameof(AlertType.UnknownDevice), nameof(AlertType.MatchConflict), nameof(AlertType.HostnameUncorroborated)]);
        // These name a push agent, always by its host name.
        if (SwitchedOff(input, FieldKeys.Hostname)) hidden.UnionWith([nameof(AlertType.AgentErrors), nameof(AlertType.AgentApprovalPending)]);
        return new ReportTable("Alerts", "Alerts", "One row per alert, open and resolved", 1,
            [
                new("AlertId", ReportType.Text, "Identifies the alert"), new("Type", ReportType.Text, "Kind of alert"), new("Title", ReportType.Text, "What it is about"),
                new("Status", ReportType.Text, "Open, acknowledged, muted or resolved"), new("DeviceId", ReportType.Text, "The device, see Devices; empty when it is about none"),
                new("AssetId", ReportType.Text, "Asset-ID of the device in TOPdesk"), new("FirstRaised", ReportType.Time, "When it was first raised"),
                new("LastRaised", ReportType.Time, "When it was last raised"), new("Resolved", ReportType.Time, "When it was resolved"),
                new("Occurrences", ReportType.Whole, "How often it was raised"),
            ],
            (after, ct) => Batches<Guid>(after, k => GuidKey(k[0]!), input.Db, async (db, last, ct2) =>
            {
                var rows = await (from a in db.Alerts.AsNoTracking()
                                  join d in db.Devices.AsNoTracking() on a.DeviceId equals d.Id into ds
                                  from d in ds.DefaultIfEmpty()
                                  where last == null || a.Id > last
                                  orderby a.Id
                                  select new { a.Id, a.Type, a.Title, a.Status, a.DeviceId, Name = d == null ? null : d.TopdeskName, a.FirstRaisedAt, a.LastRaisedAt, a.ResolvedAt, a.OccurrenceCount })
                    .Take(BatchSize).ToListAsync(ct2);
                return rows.Select(a => (a.Id, new object?[]
                {
                    Id(a.Id), input.Names.AlertType(a.Type), hidden.Contains(a.Type) ? input.Names.AlertType(a.Type) : a.Title, input.Names.AlertStatus(a.Status),
                    a.DeviceId is { } device ? Id(device) : null, a.Name, Local(a.FirstRaisedAt), Local(a.LastRaisedAt), Local(a.ResolvedAt), (long)a.OccurrenceCount,
                })).ToList();
            }, ct)) { Counter = Counted(input, db => db.Alerts) };
    }

    private static ReportTable Changes(ReportingInput input)
    {
        // Only values that reach a TOPdesk field, and none that also reaches a field that is not in the feed.
        var published = input.Config.Fields.Where(f => f.Published).Select(f => f.Id).Append("name").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var keys = input.Mapping.HardwareTemplates.SelectMany(t => t.Fields).GroupBy(f => f.FieldKey, StringComparer.Ordinal)
            .Where(g => g.All(f => published.Contains(f.TopdeskFieldId))).Select(g => g.Key).ToList();
        return new ReportTable("Changes", "Changes", "One row per value that changed on a device. First values are left out", 1,
            [
                new("ChangeId", ReportType.Whole, "Identifies the change"), new("DeviceId", ReportType.Text, "The device, see Devices"),
                new("AssetId", ReportType.Text, "Asset-ID of the device in TOPdesk"), new("Field", ReportType.Text, "What changed"), new("FieldKey", ReportType.Text, "Key of the field in TopFeed"),
                new("OldValue", ReportType.Text, "Value before"), new("NewValue", ReportType.Text, "Value after"), new("Source", ReportType.Text, "Source of the new value"),
                new("ChangedAt", ReportType.Time, "When TopFeed noticed the change"),
            ],
            (after, ct) => Batches<long>(after, k => (long)k[0]!, input.Db, async (db, last, ct2) =>
            {
                var rows = await (from h in Known(db)
                                  join d in InTopdesk(db) on h.DeviceId equals d.Id
                                  where last == null || h.Id > last
                                  orderby h.Id
                                  select new { h.Id, h.DeviceId, d.TopdeskName, h.FieldKey, h.OldValue, h.NewValue, h.Source, h.At })
                    .Take(BatchSize).ToListAsync(ct2);
                return rows.Select(h => (h.Id, new object?[]
                {
                    h.Id, Id(h.DeviceId), h.TopdeskName, input.Names.Field(h.FieldKey), h.FieldKey, h.OldValue, h.NewValue, input.Names.Source(h.Source), Local(h.At),
                })).ToList();
            }, ct))
        {
            Counter = Counted(input, db => from h in Known(db) join d in InTopdesk(db) on h.DeviceId equals d.Id select h.Id),
        };

        IQueryable<DeviceFieldHistoryEntity> Known(TopFeedDbContext db) => db.FieldHistory.AsNoTracking().Where(h => h.OldValue != null && keys.Contains(h.FieldKey));
    }

    private static ReportTable Trends(ReportingInput input)
    {
        // The counts per template are for the dashboards only: the measures here would add up to twice the devices.
        // Counts by operating system tell its values, so they go together with the field.
        List<string> hidden = [];
        if (SwitchedOff(input, FieldKeys.OsName)) hidden.AddRange([TrendRecorder.OperatingSystem, TrendRecorder.OperatingSystemVersion]);
        else if (SwitchedOff(input, FieldKeys.OsVersion)) hidden.Add(TrendRecorder.OperatingSystemVersion);
        hidden.AddRange(new[]
        {
            (TrendRecorder.Encryption, FieldKeys.BitLocker), (TrendRecorder.Encryption, FieldKeys.IsEncrypted), (TrendRecorder.Tpm, FieldKeys.Tpm), (TrendRecorder.SecureBoot, FieldKeys.SecureBoot),
            (TrendRecorder.BiosPassword, FieldKeys.BiosPassword), (TrendRecorder.Compliance, FieldKeys.ComplianceState),
        }.Where(m => SwitchedOff(input, m.Item2)).Select(m => m.Item1));
        return new ReportTable("Trends", "Trends", "Number of devices and open alerts per day, by what is counted", 3,
            [
                new("Day", ReportType.Day, "The day. The last sync of the day counts"),
                new("Measure", ReportType.Text, "What is counted: Operating system, Operating system version, Template, Status, Activity, Source, Drive encryption, TPM, Secure Boot, BIOS password, Intune compliance or Open alerts"),
                new("Value", ReportType.Text, "For example the name of the operating system"),
                new("Count", ReportType.Whole, "Number of devices without archived ones, or of open alerts"),
            ],
            Read) { Counter = Counted(input, db => db.TrendCounts.Where(t => t.Template == "" && !hidden.Contains(t.Measure))) };

        async IAsyncEnumerable<object?[]> Read(object?[]? after, [EnumeratorCancellation] CancellationToken ct)
        {
            DateOnly from, to;
            await using (var db = await input.Db.CreateDbContextAsync(ct))
            {
                var first = await db.TrendCounts.MinAsync(t => (DateOnly?)t.Day, ct);
                var last = await db.TrendCounts.MaxAsync(t => (DateOnly?)t.Day, ct);
                if (first is null || last is null) yield break;
                (from, to) = (after is not null && (DateOnly)after[0]! > first ? (DateOnly)after[0]! : first.Value, last.Value);
            }
            // Whole days are read, because the names shown are sorted here and not in the database.
            for (; from <= to; from = from.AddDays(TrendDays))
            {
                List<TrendCountEntity> rows;
                var until = from.AddDays(TrendDays);
                await using (var db = await input.Db.CreateDbContextAsync(ct))
                    rows = await db.TrendCounts.AsNoTracking().Where(t => t.Day >= from && t.Day < until && t.Template == "" && !hidden.Contains(t.Measure)).ToListAsync(ct);
                var sorted = rows.GroupBy(t => (t.Day, t.Measure, Value: Shown(t))).OrderBy(g => g.Key.Day).ThenBy(g => g.Key.Measure, StringComparer.Ordinal)
                    .ThenBy(g => g.Key.Value, StringComparer.Ordinal);
                foreach (var g in sorted)
                    if (after is null || Compare(g.Key, ((DateOnly)after[0]!, (string)after[1]!, (string)after[2]!)) > 0)
                        yield return [g.Key.Day, g.Key.Measure, g.Key.Value, g.Sum(t => (long)t.Count)];
            }
        }

        string Shown(TrendCountEntity t) => t.Value.Length == 0 ? ExploreEngine.EmptyValue
            : t.Measure == TrendRecorder.Source ? input.Names.Source(t.Value) : t.Measure == TrendRecorder.OpenAlerts ? input.Names.AlertType(t.Value)
            : t.Measure == TrendRecorder.Activity ? ExploreFields.ActivityText(t.Value)! : t.Value;

        static int Compare((DateOnly Day, string Measure, string Value) a, (DateOnly Day, string Measure, string Value) b) =>
            a.Day != b.Day ? a.Day.CompareTo(b.Day) : string.CompareOrdinal(a.Measure, b.Measure) is var m and not 0 ? m : string.CompareOrdinal(a.Value, b.Value);
    }

    /// <summary>Days of trends read from the database at once.</summary>
    private const int TrendDays = 60;

    private static ReportTable SoftwareTrends(ReportingInput input) =>
        new("SoftwareTrends", "SoftwareTrends", "Number of devices per week and software version", 2,
            [
                new("Week", ReportType.Day, "The Monday of the week. The last sync of the week counts"), new("SoftwareId", ReportType.Text, "The software version, see Software. It may be gone there"),
                new("Product", ReportType.Text, "Software product"), new("Version", ReportType.Text, "Version as text"),
                new("Devices", ReportType.Whole, "Number of devices with this version, without archived ones"),
            ],
            (after, ct) => Batches<(DateOnly Week, Guid Version)>(after, k => ((DateOnly)k[0]!, GuidKey(k[1]!)), input.Db, async (db, last, ct2) =>
            {
                var query = db.SoftwareTrends.AsNoTracking();
                if (last is var (week, version)) query = query.Where(t => t.Week > week || t.Week == week && t.VersionId > version);
                var rows = await query.OrderBy(t => t.Week).ThenBy(t => t.VersionId).Take(BatchSize).ToListAsync(ct2);
                return rows.Select(t => ((t.Week, t.VersionId), new object?[] { t.Week, Id(t.VersionId), t.Product, t.Version, (long)t.Devices })).ToList();
            }, ct)) { Counter = Counted(input, db => db.SoftwareTrends) };

    /// <summary>
    /// The fields a saved view filters or groups by although they are not in the feed. Such a view is left out: without
    /// the filter it would show other rows, and with it the rows themselves would tell the value.
    /// </summary>
    public static IReadOnlyList<string> MissingFields(ExploreSnapshot data, ReportingConfig config, ExploreQuery q) =>
        q.Filters.Select(f => f.Field).Concat(q.GroupBy.Take(2)).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(key => !InFeed(config, key)).Select(key => data.FieldsByKey.TryGetValue(key, out var f) ? f.Name : key).ToList();

    private static bool InFeed(ReportingConfig config, string key) =>
        key.StartsWith(ExploreFields.AccessPrefix, StringComparison.OrdinalIgnoreCase) ? config.IncludeAccess
        : ExploreFields.Facts.Contains(key) ? false
        : !key.StartsWith(ExploreFields.TopdeskPrefix, StringComparison.OrdinalIgnoreCase)
          || config.Fields.Any(f => f.Published && string.Equals(f.Id, key[ExploreFields.TopdeskPrefix.Length..], StringComparison.OrdinalIgnoreCase));

    private static ReportTable? View(ReportingInput input, ExploreSavedView view, IReadOnlyList<DeviceColumn> deviceColumns, DateTimeOffset now)
    {
        var table = input.Config.Views.FirstOrDefault(v => string.Equals(v.Key, view.Name, StringComparison.OrdinalIgnoreCase)).Value;
        if (table is null || MissingFields(input.Data, input.Config, view.Query).Count > 0) return null;
        // Columns that are not in the feed are left out before the view runs, so that its search does not find their values either.
        var q = view.Query with { Columns = view.Query.Columns.Where(c => InFeed(input.Config, c)).ToList() };
        var byDevice = deviceColumns.Where(c => c.Key.Length > 0).ToDictionary(c => c.Key, StringComparer.OrdinalIgnoreCase);
        var byInstall = InstallColumns.ToDictionary(c => c.Key, StringComparer.OrdinalIgnoreCase);
        var description = $"Saved view \"{view.Name}\" of the Explore page";
        ReportColumn? Known(string key) => byDevice.TryGetValue(key, out var d) ? d.Column : byInstall.TryGetValue(key, out var i) ? i.Column
            : key == ExploreFields.InstalledSoftware ? SoftwareList : key == ExploreFields.Devices ? DeviceCount : null;

        // The columns of a view do not depend on the rows, so they are known without running it.
        var shape = ExploreEngine.Run(new ExploreSnapshot { Fields = input.Data.Fields }, q, now);
        if (q.GroupBy.Count > 0 && q.Display != "table")
        {
            if (shape.GroupColumns.Count == 0 || shape.GroupColumns.Any(c => Known(c.Key) is null)) return null;
            // A group is a text, also of a number or date.
            var names = shape.GroupColumns.Select(c => Known(c.Key)! with { Type = ReportType.Text }).ToList();
            return new ReportTable(table, view.Name, description, 1, [RowNumber, .. names, DeviceCount],
                (after, _) => From(After(ExploreEngine.Run(input.Data, q, now).Groups.Select((g, n) =>
                    (object?[])[n + 1L, .. g.Keys.Select(k => k == ExploreEngine.EmptyValue ? null : k), (long)g.Devices]), after))) { Paged = false };
        }

        // Several values in one cell ("8.0, 24.8") are a text. One value has the type of its field.
        var cells = shape.Columns.Select((c, at) =>
        {
            if (Known(c.Key) is not { } column) return ((ReportColumn Column, Func<ExploreRow, object?> Value)?)null;
            if (q.View != ExploreView.Software && byDevice.TryGetValue(c.Key, out var d))
                return (column, r => r.DeviceId is { } id && input.Data.DevicesById.TryGetValue(id, out var device) ? d.Value(device) : null);
            if (q.View != ExploreView.Devices && byInstall.TryGetValue(c.Key, out var i))
                return (column, r => r.Install is { } install ? i.Value(install) : null);
            var type = c.Key == ExploreFields.Devices ? ReportType.Whole : ReportType.Text;
            return (column with { Type = type }, r => ReportValue.Parse(r.Cells[at], type));
        }).OfType<(ReportColumn Column, Func<ExploreRow, object?> Value)>().ToList();
        return new ReportTable(table, view.Name, description, 1, [RowNumber, .. cells.Select(c => c.Column)],
            (after, _) => From(After(ExploreEngine.Run(input.Data, q, now).Rows.Select((r, n) => (object?[])[n + 1L, .. cells.Select(c => c.Value(r))]), after))) { Paged = false };
    }

    private static IEnumerable<object?[]> After(IEnumerable<object?[]> rows, object?[]? after) => after is null ? rows : rows.SkipWhile(r => (long)r[0]! <= (long)after[0]!);

    private static bool After(string id, object?[]? after) => after is null || string.CompareOrdinal(id, (string)after[0]!) > 0;

    /// <summary>Lower case with dashes: sorted as text these are in the order PostgreSQL has for the IDs.</summary>
    private static string Id(Guid id) => id.ToString("D");

    /// <summary>The ID out of a page link. A link someone made up starts at the first row.</summary>
    private static Guid GuidKey(object part) => Guid.TryParse((string)part, out var id) ? id : Guid.Empty;

    private static object? Local(DateTimeOffset? at) => at?.ToLocalTime();

#pragma warning disable CS1998 // the rows are in memory already
    private static async IAsyncEnumerable<object?[]> From(IEnumerable<object?[]> rows)
    {
        foreach (var row in rows) yield return row;
    }
#pragma warning restore CS1998

    /// <summary>Reads a table of the database part by part, each part from its own short query after the last key.</summary>
    internal static async IAsyncEnumerable<object?[]> Batches<TKey>(object?[]? after, Func<object?[], TKey> key, IDbContextFactory<TopFeedDbContext> factory,
        Func<TopFeedDbContext, TKey?, CancellationToken, Task<List<(TKey Key, object?[] Row)>>> read, [EnumeratorCancellation] CancellationToken ct) where TKey : struct
    {
        TKey? last = after is null ? null : key(after);
        while (true)
        {
            List<(TKey Key, object?[] Row)> rows;
            await using (var db = await factory.CreateDbContextAsync(ct)) rows = await read(db, last, ct);
            foreach (var (_, row) in rows) yield return row;
            if (rows.Count < BatchSize) yield break;
            last = rows[^1].Key;
        }
    }
}
