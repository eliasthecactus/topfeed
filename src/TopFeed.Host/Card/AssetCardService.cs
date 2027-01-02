using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Microsoft.EntityFrameworkCore;
using TopFeed.Core.Classification;
using TopFeed.Core.Dns;
using TopFeed.Core.Merging;
using TopFeed.Core.Model;
using TopFeed.Core.Normalization;
using TopFeed.Core.Reconciliation;
using TopFeed.Host.Components.Shared;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;

namespace TopFeed.Host.Card;

/// <summary>
/// Loads what the card of an asset shows inside TOPdesk. People see it without signing in to TopFeed, so everything here is
/// picked by name: a new field or alert detail is not on the card until someone adds it. Left out on purpose are local
/// accounts, SSH keys and the user who logged on last. Remote access and firewall are only on it when an admin chose so.
/// </summary>
public sealed class AssetCardService(IDbContextFactory<TopFeedDbContext> dbFactory, IntegrationStore integrations, SettingsStore settings)
{
    private const int MaxMachines = 30, MaxAlerts = 8, MaxChanges = 10, MaxChangesPerField = 3, MaxVolumes = 12, MaxAddresses = 8, MaxOthers = 10, MaxWeeks = 26, MaxDnsNames = 12;

    /// <summary>The fields whose changes are shown.</summary>
    public static readonly IReadOnlyList<string> ChangeFields =
    [
        FieldKeys.Hostname, FieldKeys.Manufacturer, FieldKeys.Model, FieldKeys.Serial, FieldKeys.OsName, FieldKeys.OsVersion, FieldKeys.Cpu, FieldKeys.RamMb,
        FieldKeys.DiskTotalGb, FieldKeys.PrimaryUser, FieldKeys.IpAddress, FieldKeys.Domain, FieldKeys.OuPath, FieldKeys.HypervisorHost, FieldKeys.Cluster, FieldKeys.Activity,
    ];

    /// <summary>The card of the TOPdesk asset; null when TopFeed has no device and no software with this ID.</summary>
    /// <param name="remoteAccess">With remote access and firewall (<see cref="TopdeskCardConfig.ShowRemoteAccess"/>).</param>
    public async Task<AssetCard?> LoadAsync(string assetId, bool remoteAccess, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        // Without a read time the asset is not in the inventory any more (deleted in TOPdesk, or its template is not used).
        var device = await db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.TopdeskAssetId == assetId && d.TopdeskReadAt != null, ct);
        return device is not null ? await DeviceAsync(db, device, remoteAccess, ct) : await SoftwareAsync(db, assetId, ct);
    }

    // ---------- hardware ----------

    private async Task<DeviceAssetCard> DeviceAsync(TopFeedDbContext db, DeviceEntity d, bool remoteAccess, CancellationToken ct)
    {
        var merged = Json.TryRead<Dictionary<string, MergedField>>(d.MergedJson) ?? [];
        string? Value(string key) => merged.GetValueOrDefault(key)?.Value is { } v && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;

        var configs = await integrations.GetConfigsAsync(ct);
        var entities = await db.SourceRecords.AsNoTracking().Where(r => r.DeviceId == d.Id && !r.IsDeleted && r.SupersededBy == null).ToListAsync(ct);
        var records = entities.Select(e => (Entity: e, Record: Json.TryRead<SourceRecord>(e.NormalizedJson))).ToList();
        var sources = entities.Select(e => (Kind: Enum.TryParse<SourceKind>(e.Source, out var k) ? k : (SourceKind?)null, e.LastSeenAt)).Where(s => s.Kind is not null)
            .GroupBy(s => s.Kind!.Value).Select(g => new CardSource(g.Key, g.Max(s => s.LastSeenAt)))
            .OrderByDescending(s => s.LastSeen ?? DateTimeOffset.MinValue).ToList();

        var agentIds = entities.Where(e => e.Source == nameof(SourceKind.PushAgent)).Select(e => e.RecordId).ToList();
        var checkIn = agentIds.Count == 0 ? null : await db.AgentEnrollments.AsNoTracking()
            .Where(e => agentIds.Contains(e.AgentId) && e.Status == "approved").MaxAsync(e => e.LastCheckInAt, ct);

        var drives = DriveList.Choose(records.Where(r => r.Record is not null).Select(r => (r.Record!, r.Entity.LastSeenAt)));
        var access = !remoteAccess ? null : records.Where(r => r.Record?.Access is not null).OrderByDescending(r => r.Entity.LastSeenAt).Select(r => r.Record!.Access).FirstOrDefault();
        var alerts = await db.Alerts.AsNoTracking().Where(a => a.DeviceId == d.Id && (a.Status == "open" || a.Status == "acknowledged"))
            .OrderByDescending(a => a.Status == "open").ThenByDescending(a => a.FirstRaisedAt).Take(MaxAlerts)
            .Select(a => new { a.Title, a.FirstRaisedAt, a.Status }).ToListAsync(ct);

        // People know a host and a virtual machine by the hostname; the name of the asset can be a mere number.
        var hostnameOrName = DeviceValue.HostnameOrName(DeviceValue.HostnameFields(await settings.MappingAsync(ct)));
        var parent = await db.Relations.AsNoTracking().FirstOrDefaultAsync(r => r.ChildDeviceId == d.Id, ct);
        var host = parent?.ParentDeviceId is { } hostId
            ? await db.Devices.AsNoTracking().Where(x => x.Id == hostId).Select(hostnameOrName).FirstOrDefaultAsync(ct) : null;
        var machines = db.Relations.AsNoTracking().Where(r => r.ParentDeviceId == d.Id)
            .Join(db.Devices.AsNoTracking().Where(x => x.TopdeskReadAt != null), r => r.ChildDeviceId, x => x.Id, (r, x) => x);
        var machineCount = await machines.CountAsync(ct);

        var dns = Json.TryRead<List<DeviceDnsName>>(d.DnsNamesJson) ?? [];
        return new DeviceAssetCard(d.TopdeskName, d.Id)
        {
            Kind = Kind(d),
            Activity = d.ActivityState,
            LastSeen = d.LastSeenAt,
            Facts = Facts(Value, d.TopdeskName, Addresses(Value, records.Select(r => r.Record).OfType<SourceRecord>())),
            Links = DeviceLinkList.Of(d, Value, records, configs, await settings.SupportLinksAsync(ct)),
            Security = SecurityFacts.Of(Value, drives?.Drives ?? []),
            RemoteAccess = access is null ? [] : RemoteAccessText.Rows(access.Remote).ToList(),
            Sources = sources,
            AgentCheckIn = checkIn,
            Missing = Missing(d, Value(FieldKeys.OsFamily), sources.Select(s => s.Source).ToHashSet(), configs),
            Volumes = Volumes(drives?.Drives ?? []),
            VolumesFrom = drives is { } from ? Display.Source(from.Source) : null,
            Alerts = alerts.Select(a => new CardAlert(WithoutName(a.Title, d.TopdeskName), a.FirstRaisedAt, a.Status == "acknowledged")).ToList(),
            Changes = await ChangesAsync(db, d.Id, ct),
            DnsNames = dns.OrderBy(n => n.Type == DnsType.CNAME).Take(MaxDnsNames).Select(n => (n.Name, n.PointsTo)).ToList(),
            DnsNameCount = dns.Count,
            RunsOn = parent is null ? null : new CardPlacement(host, parent.Cluster, parent.PlacementSince),
            Machines = machineCount == 0 ? [] : await machines.Select(hostnameOrName)
                .OrderBy(n => n.ToLower()).ThenBy(n => n).Take(MaxMachines).ToListAsync(ct),
            MachineCount = machineCount,
        };
    }

    internal static string Kind(DeviceEntity d) => (d.DeviceType, d.ServerRole, d.ServerType, d.DeviceClass) switch
    {
        (nameof(DeviceType.Server), nameof(ServerRole.Hypervisor), _, _) => "Hypervisor host",
        (nameof(DeviceType.Server), _, nameof(ServerType.Virtual), _) => "Virtual server",
        (nameof(DeviceType.Server), _, nameof(ServerType.BareMetal), _) => "Physical server",
        (nameof(DeviceType.Computer), _, _, nameof(DeviceClass.Virtual) or nameof(DeviceClass.VdiPersistent)) => "Virtual computer",
        _ => Display.Type(d.DeviceType),
    };

    private static List<(string, string)> Facts(Func<string, string?> value, string assetName, IReadOnlyList<string> addresses)
    {
        var facts = new List<(string, string)>();
        void Add(string label, string? text) { if (!string.IsNullOrWhiteSpace(text)) facts.Add((label, text)); }

        Add("Primary user", value(FieldKeys.PrimaryUser));
        Add(addresses.Count == 1 ? "IP address" : "IP addresses", string.Join(", ", addresses));
        if (value(FieldKeys.Hostname) is { } hostname && !string.Equals(hostname, assetName, StringComparison.OrdinalIgnoreCase)) Add("Hostname", hostname);
        Add("Model", Joined(value(FieldKeys.Manufacturer), value(FieldKeys.Model)));
        Add("Serial number", value(FieldKeys.Serial));
        Add("Operating system", OsNames.Describe(value(FieldKeys.OsName), value(FieldKeys.OsVersion), value(FieldKeys.OsRelease)));
        Add("Warranty", Warranty.Describe(value(FieldKeys.WarrantyEnd), value(FieldKeys.WarrantyName), LocalTime.Today(DateTimeOffset.UtcNow)));
        Add("Processor", value(FieldKeys.Cpu));
        Add("Memory", Shown(FieldKeys.RamMb, value(FieldKeys.RamMb)));
        Add("Domain", value(FieldKeys.Domain));
        return facts;
    }

    /// <summary>Two values as one text; the first is left out when the second starts or ends with the same words.</summary>
    internal static string? Joined(string? first, string? second) =>
        first is null ? second : second is null ? first
        : second.StartsWith(first, StringComparison.OrdinalIgnoreCase) ? second
        : first.EndsWith(second, StringComparison.OrdinalIgnoreCase) ? first
        : $"{first} {second}";

    /// <summary>The addresses people can reach the device under, IPv4 first: none that only work on the same cable or on the device itself.</summary>
    public static IReadOnlyList<string> Addresses(Func<string, string?> value, IEnumerable<SourceRecord> records) =>
        new[] { value(FieldKeys.IpAddress), value(FieldKeys.PrivateIpAddresses) }.OfType<string>().SelectMany(v => v.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries))
            .Concat(records.SelectMany(r => r.Adapters).SelectMany(a => a.IpAddresses ?? []))
            // Some sources add the length of the network: 10.0.0.5/24.
            .Select(a => IPAddress.TryParse(a.Trim().Split('/')[0], out var ip) ? ip : null).OfType<IPAddress>()
            .Where(ip => !IPAddress.IsLoopback(ip) && !ip.IsIPv6LinkLocal && !ip.IsIPv6Multicast && !ip.Equals(IPAddress.Any) && !ip.Equals(IPAddress.IPv6Any)
                         && !(ip.AddressFamily == AddressFamily.InterNetwork && ip.GetAddressBytes() is [169, 254, ..]))
            .Distinct().OrderBy(ip => ip.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
            .Take(MaxAddresses).Select(ip => ip.ToString()).ToList();

    /// <summary>
    /// The protection and the agent that do not know the device. Only what is switched on in TopFeed, and only for computers
    /// and servers with an operating system of their own: a hypervisor, a phone or a switch runs neither.
    /// </summary>
    private static IReadOnlyList<string> Missing(DeviceEntity d, string? osFamily, IReadOnlySet<SourceKind> known, IReadOnlyList<IntegrationConfig> configs)
    {
        if (known.Count == 0 || d.DeviceType is not (nameof(DeviceType.Computer) or nameof(DeviceType.Server))) return [];
        if (d.ServerRole == nameof(ServerRole.Hypervisor) || string.Equals(osFamily, nameof(OsFamily.Esxi), StringComparison.OrdinalIgnoreCase)) return [];
        var on = configs.Where(c => c.Enabled && c.Type != IntegrationType.Topdesk).Select(c => c.SourceKind).ToHashSet();
        var missing = new List<string>();
        var sensors = new[] { SourceKind.CrowdStrike, SourceKind.SentinelOne }.Where(on.Contains).ToList();
        if (sensors.Count > 0 && !sensors.Any(known.Contains)) missing.Add($"No security sensor: not in {string.Join(" or ", sensors.Select(s => Display.Source(s)))}");
        if (on.Contains(SourceKind.PushAgent) && !known.Contains(SourceKind.PushAgent)) missing.Add("No push agent");
        return missing;
    }

    private static List<CardVolume> Volumes(IReadOnlyList<Drive> drives) => drives
        .SelectMany(d => d.Volumes is { Count: > 0 } volumes
            ? volumes.Select(v => new CardVolume(v.Name, v.SizeMb is { } mb ? DrivesGrid.SizeText((long)Math.Round(mb / 1024m)) : null, v.UsedPercent))
            : [new CardVolume(d.Name, DrivesGrid.SizeText(d.SizeGb), null)])
        .Take(MaxVolumes).ToList();

    /// <summary>
    /// The latest changes. A first value is none, and a field that changes all the time (an address from DHCP) gets only a few
    /// lines, so that it does not push out the others.
    /// </summary>
    private static async Task<IReadOnlyList<CardChange>> ChangesAsync(TopFeedDbContext db, Guid deviceId, CancellationToken ct)
    {
        var fields = ChangeFields.ToList();
        var history = await db.FieldHistory.AsNoTracking()
            .Where(h => h.DeviceId == deviceId && fields.Contains(h.FieldKey) && h.OldValue != null && h.OldValue != "" && h.NewValue != null)
            .OrderByDescending(h => h.At).ThenByDescending(h => h.Id).Take(500)
            .Select(h => new { h.Id, h.FieldKey, h.OldValue, h.NewValue, h.At }).ToListAsync(ct);
        return history.GroupBy(h => h.FieldKey).SelectMany(g => g.Take(MaxChangesPerField)).OrderByDescending(h => h.At).ThenByDescending(h => h.Id).Take(MaxChanges)
            .Select(h => new CardChange(Display.Field(h.FieldKey), Shown(h.FieldKey, h.OldValue)!, Shown(h.FieldKey, h.NewValue)!, h.At)).ToList();
    }

    /// <summary>Memory and disks in units people use; everything else as it is.</summary>
    internal static string? Shown(string field, string? value) => field switch
    {
        FieldKeys.RamMb when decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var mb) =>
            mb < 1024 ? $"{mb:0} MB" : $"{Math.Round(mb / 1024m, 1).ToString("0.#", CultureInfo.InvariantCulture)} GB",
        FieldKeys.DiskTotalGb when long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var gb) => DrivesGrid.SizeText(gb),
        _ => value,
    };

    /// <summary>The title of an alert without the name of the device, which the card has in its heading.</summary>
    internal static string WithoutName(string title, string name)
    {
        if (name.Length == 0 || !title.StartsWith(name + ": ", StringComparison.OrdinalIgnoreCase) || title.Length <= name.Length + 2) return title;
        var rest = title[(name.Length + 2)..];
        return char.ToUpperInvariant(rest[0]) + rest[1..];
    }

    // ---------- software ----------

    private static async Task<SoftwareAssetCard?> SoftwareAsync(TopFeedDbContext db, string assetId, CancellationToken ct)
    {
        var sw = await db.SoftwareVersions.AsNoTracking().Where(v => v.TopdeskAssetId == assetId)
            .Join(db.SoftwareProducts.AsNoTracking().Where(p => !p.Excluded), v => v.ProductId, p => p.Id, (v, p) => new { v.Id, v.ProductId, v.Version, v.InstallCount, p.DisplayName, p.Publisher })
            .FirstOrDefaultAsync(ct);
        if (sw is null) return null;
        var others = db.SoftwareVersions.AsNoTracking().Where(v => v.ProductId == sw.ProductId && v.Id != sw.Id && v.InstallCount > 0);
        return new SoftwareAssetCard($"{sw.DisplayName} {sw.Version}".Trim(), sw.ProductId, sw.DisplayName, sw.Version)
        {
            Publisher = sw.Publisher,
            Devices = sw.InstallCount,
            Weeks = await WeeksAsync(db, sw.Id, ct),
            Others = (await others.OrderByDescending(v => v.InstallCount).ThenBy(v => v.Version).Take(MaxOthers).Select(v => new { v.Version, v.InstallCount }).ToListAsync(ct))
                .Select(v => (v.Version, v.InstallCount)).ToList(),
            OtherCount = await others.CountAsync(ct),
        };
    }

    /// <summary>
    /// From the first week the version was counted to the last week anything was: a week that has numbers of other software
    /// but not of this one counts 0, a week without any numbers (no sync ran) is unknown.
    /// </summary>
    private static async Task<IReadOnlyList<(DateOnly, int?)>> WeeksAsync(TopFeedDbContext db, Guid versionId, CancellationToken ct)
    {
        if (await db.SoftwareTrends.AsNoTracking().MaxAsync(t => (DateOnly?)t.Week, ct) is not { } last) return [];
        var from = last.AddDays(-7 * (MaxWeeks - 1));
        var counted = await db.SoftwareTrends.AsNoTracking().Where(t => t.VersionId == versionId && t.Week >= from).ToDictionaryAsync(t => t.Week, t => t.Devices, ct);
        if (counted.Count == 0) return [];
        var recorded = (await db.SoftwareTrends.AsNoTracking().Where(t => t.Week >= from).Select(t => t.Week).Distinct().ToListAsync(ct)).ToHashSet();
        var weeks = new List<(DateOnly, int?)>();
        for (var week = counted.Keys.Min(); week <= last; week = week.AddDays(7))
            weeks.Add((week, counted.TryGetValue(week, out var n) ? n : recorded.Contains(week) ? 0 : null));
        return weeks;
    }
}
