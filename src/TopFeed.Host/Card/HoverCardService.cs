using Microsoft.EntityFrameworkCore;
using TopFeed.Core.Classification;
using TopFeed.Core.Dns;
using TopFeed.Core.Merging;
using TopFeed.Core.Model;
using TopFeed.Core.Normalization;
using TopFeed.Host.Components.Shared;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;

namespace TopFeed.Host.Card;

/// <summary>Loads the cards that open when the mouse rests on a name. Only for people who are signed in and could open the page itself.</summary>
public sealed class HoverCardService(IDbContextFactory<TopFeedDbContext> dbFactory, SettingsStore settings)
{
    private const int MaxAlerts = 2, MaxAddresses = 2, MaxSupplied = 5, MaxVersions = 4;

    // ---------- device ----------

    /// <summary>Null when TopFeed has no such device (any more).</summary>
    public async Task<DeviceHoverCard?> DeviceAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (await db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, ct) is not { } d) return null;
        var mapping = await settings.MappingAsync(ct);
        var hostnameFields = DeviceValue.HostnameFields(mapping);
        var merged = Json.TryRead<Dictionary<string, MergedField>>(d.MergedJson) ?? [];
        string? Value(string key) => Text(merged.GetValueOrDefault(key)?.Value);

        var entities = await Records(db, id).ToListAsync(ct);
        var records = entities.Select(e => Json.TryRead<SourceRecord>(e.NormalizedJson)).OfType<SourceRecord>().ToList();
        var hostname = Text(DeviceValue.HostnameOf(d, merged, hostnameFields).Name);
        var vmName = Value(FieldKeys.VmName) ?? records.Select(r => Text(r.Field(FieldKeys.VmName))).FirstOrDefault(n => n is not null);

        var open = db.Alerts.AsNoTracking().Where(a => a.DeviceId == id && a.Status == "open");
        var alerts = await open.OrderByDescending(a => a.FirstRaisedAt).Select(a => a.Title).Take(MaxAlerts).ToListAsync(ct);

        var facts = new List<(string, string)>();
        void Add(string label, string? text) { if (Text(text) is { } t) facts.Add((label, t)); }
        var server = d.DeviceType == nameof(DeviceType.Server);
        var isVirtual = d.ServerType == nameof(ServerType.Virtual) || d.DeviceClass is nameof(DeviceClass.Virtual) or nameof(DeviceClass.VdiPersistent);

        if (hostname is not null) Add("Hostname", hostname);
        else Add("VM name", vmName);
        Add("Primary user", Value(FieldKeys.PrimaryUser));
        // The model and the serial number of a virtual machine are those of the hypervisor's software.
        if (!isVirtual)
        {
            Add("Model", AssetCardService.Joined(Value(FieldKeys.Manufacturer), Value(FieldKeys.Model)));
            Add("Serial number", Value(FieldKeys.Serial));
        }
        Add("Operating system", OsNames.Describe(Value(FieldKeys.OsName), Value(FieldKeys.OsVersion), Value(FieldKeys.OsRelease)));
        if (server || isVirtual)
        {
            var cores = Value(FieldKeys.CpuCores) is { } n ? $"{n} {(n == "1" ? "core" : "cores")}" : null;
            var memory = AssetCardService.Shown(FieldKeys.RamMb, Value(FieldKeys.RamMb));
            Add(cores is null ? "Memory" : memory is null ? "CPU" : "CPU and memory", string.Join(", ", new[] { cores, memory }.OfType<string>()));
            Add("System drive used", Value(FieldKeys.SystemDriveUsed) is { } used ? $"{used} %" : null);
        }
        var addresses = AssetCardService.Addresses(Value, records);
        Add(addresses.Count == 1 ? "IP address" : "IP addresses", Some(addresses, MaxAddresses));
        var dns = (Json.TryRead<List<DeviceDnsName>>(d.DnsNamesJson) ?? []).Select(x => x.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        Add(dns.Count == 1 ? "DNS name" : "DNS names", Some(dns, 1));
        Add("Runs on", await HostAsync(db, id, hostnameFields, ct) ?? Joined(Value(FieldKeys.HypervisorHost), Value(FieldKeys.Cluster)));
        var machines = await db.Relations.AsNoTracking().CountAsync(r => r.ParentDeviceId == id && db.Devices.Any(x => x.Id == r.ChildDeviceId && x.TopdeskReadAt != null), ct);
        Add("Virtual machines", machines == 0 ? null : Fmt(machines));
        Add("Location", Value(FieldKeys.Location));
        Add("Warranty", Warranty.Describe(Value(FieldKeys.WarrantyEnd), Value(FieldKeys.WarrantyName), LocalTime.Today(DateTimeOffset.UtcNow)));

        return new DeviceHoverCard(new DeviceLabel(d.TopdeskName, hostname ?? vmName))
        {
            Kind = string.Join(" · ", new[]
            {
                mapping.Template(d.TemplateKey)?.Name, server || isVirtual ? AssetCardService.Kind(d) : mapping.Template(d.TemplateKey) is null ? Display.Type(d.DeviceType) : null,
                d.TopdeskArchived ? "Archived" : Text(d.TopdeskStatus),
            }.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)),
            Type = Enum.TryParse<DeviceType>(d.DeviceType, out var type) ? type : default,
            Activity = d.ActivityState,
            Alerts = alerts.Select(a => AssetCardService.WithoutName(a, d.TopdeskName)).ToList(),
            AlertCount = alerts.Count < MaxAlerts ? alerts.Count : await open.CountAsync(ct),
            Facts = facts,
            Sources = entities.Select(e => (Kind: Enum.TryParse<SourceKind>(e.Source, out var k) ? k : (SourceKind?)null, e.LastSeenAt, e.IsWeakLink)).Where(s => s.Kind is not null)
                .GroupBy(s => s.Kind!.Value).OrderByDescending(g => g.Max(s => s.LastSeenAt) ?? DateTimeOffset.MinValue).ThenBy(g => Display.Source(g.Key))
                .Select(g => (g.Key, g.All(s => s.IsWeakLink))).ToList(),
            LastSeen = d.LastSeenAt,
        };
    }

    private static IQueryable<SourceRecordEntity> Records(TopFeedDbContext db, Guid deviceId) =>
        db.SourceRecords.AsNoTracking().Where(r => r.DeviceId == deviceId && !r.IsDeleted);

    /// <summary>The host of a virtual machine with its cluster; null when the machine has none that is in TOPdesk.</summary>
    private static async Task<string?> HostAsync(TopFeedDbContext db, Guid id, IReadOnlyList<string> hostnameFields, CancellationToken ct)
    {
        var relation = await db.Relations.AsNoTracking().FirstOrDefaultAsync(r => r.ChildDeviceId == id, ct);
        if (relation?.ParentDeviceId is not { } parent) return null;
        return await LabelAsync(db, parent, hostnameFields, ct) is { } host ? Joined(host.ToString(), relation.Cluster) : null;
    }

    private static async Task<DeviceLabel?> LabelAsync(TopFeedDbContext db, Guid id, IReadOnlyList<string> hostnameFields, CancellationToken ct)
    {
        var devices = db.Devices.AsNoTracking().Where(d => d.Id == id);
        if (await devices.Select(d => d.TopdeskName).FirstOrDefaultAsync(ct) is not { } name) return null;
        var machine = Text(await devices.Select(DeviceValue.Hostname(hostnameFields)).FirstOrDefaultAsync(ct))
                      ?? Text(await devices.Select(DeviceValue.Merged(FieldKeys.VmName)).FirstOrDefaultAsync(ct));
        return new DeviceLabel(name, machine);
    }

    // ---------- source ----------

    /// <summary>Null when the source has no record of the device (any more).</summary>
    public async Task<SourceHoverCard?> SourceAsync(Guid deviceId, SourceKind source, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var name = source.ToString();
        var records = await Records(db, deviceId).Where(r => r.Source == name).ToListAsync(ct);
        if (records.OrderBy(r => r.SupersededBy is not null).ThenBy(r => r.IsWeakLink).ThenByDescending(r => r.LastSeenAt).FirstOrDefault() is not { } r) return null;
        if (await LabelAsync(db, deviceId, DeviceValue.HostnameFields(await settings.MappingAsync(ct)), ct) is not { } device) return null;
        var mergedJson = await db.Devices.AsNoTracking().Where(d => d.Id == deviceId).Select(d => d.MergedJson).FirstOrDefaultAsync(ct);
        var supplied = (Json.TryRead<Dictionary<string, MergedField>>(mergedJson) ?? []).Where(f => f.Value.Source == source).Select(f => f.Key).ToHashSet();

        var facts = new List<(string, string)> { ("Linked by", Display.Method(r.MatchMethod)) };
        if (Text(r.Hostname) is { } hostname) facts.Add(("Hostname there", hostname));
        else if (Text(Json.TryRead<SourceRecord>(r.NormalizedJson)?.Field(FieldKeys.VmName)) is { } vmName) facts.Add(("VM name there", vmName));
        if (Text(r.Serial) is { } serial) facts.Add(("Serial number there", serial));
        facts.Add(("Last seen", r.LastSeenAt is null ? "No date" : Web.Components.Fmt.Ago(r.LastSeenAt)));
        // What people look for first, then the rest by name.
        var order = AssetCardService.ChangeFields.ToList();
        var fields = supplied.OrderBy(f => order.IndexOf(f) is var at and >= 0 ? at : order.Count).ThenBy(Display.Field).Select(Display.Field).ToList();
        facts.Add(("Supplies", fields.Count == 0 ? "Nothing, other sources come first" : Some(fields, MaxSupplied)!));
        return new SourceHoverCard(source, device) { Weak = r.IsWeakLink, Records = records.Count, Facts = facts };
    }

    // ---------- software ----------

    /// <summary>Null when the catalog has no such product (any more). A version it does not have is left out.</summary>
    public async Task<SoftwareHoverCard?> SoftwareAsync(Guid productId, string? version, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (await db.SoftwareProducts.AsNoTracking().FirstOrDefaultAsync(p => p.Id == productId, ct) is not { } product) return null;
        var versions = db.SoftwareVersions.AsNoTracking().Where(v => v.ProductId == productId);
        var installs = from s in db.DeviceSoftware.AsNoTracking()
                       join v in versions on s.VersionId equals v.Id
                       select new { s.DeviceId, v.Version };
        var counts = (await installs.GroupBy(i => i.Version).Select(g => new { Version = g.Key, Devices = g.Count() }).ToListAsync(ct))
            .OrderByDescending(v => v.Devices).ThenByDescending(v => v.Version, Comparer<string>.Create(Infrastructure.Explore.ExploreEngine.NaturalCompare))
            .Select(v => (v.Version, v.Devices)).ToList();

        var chosen = version is not null && await versions.AnyAsync(v => v.Version == version, ct) ? version : null;
        var shown = counts.Take(MaxVersions).ToList();
        if (chosen is not null && shown.All(v => v.Version != chosen))
        {
            if (shown.Count == MaxVersions) shown.RemoveAt(MaxVersions - 1);
            shown.Add((chosen, counts.FirstOrDefault(v => v.Version == chosen).Devices));
        }
        return new SoftwareHoverCard(product.DisplayName, chosen)
        {
            Publisher = Text(product.Publisher),
            Excluded = product.Excluded,
            Devices = await installs.Select(i => i.DeviceId).Distinct().CountAsync(ct),
            Unlinked = await db.ClusterSoftware.AsNoTracking().Where(s => versions.Any(v => v.Id == s.VersionId)).Select(s => s.ClusterId).Distinct().CountAsync(ct),
            Versions = shown,
            VersionCount = Math.Max(counts.Count, shown.Count),
        };
    }

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? Joined(string? host, string? cluster) => host is null ? null : string.IsNullOrWhiteSpace(cluster) ? host : $"{host}, {cluster.Trim()}";

    private static string Fmt(int n) => Web.Components.Fmt.Number(n);

    /// <summary>The first values, and how many more there are.</summary>
    private static string? Some(IReadOnlyList<string> values, int max) => values.Count == 0 ? null
        : string.Join(", ", values.Take(max)) + (values.Count > max ? $" and {Fmt(values.Count - max)} more" : "");
}
