using System.Text.Json;
using System.Text.RegularExpressions;
using TopFeed.Core.Model;
using TopFeed.Core.Normalization;
using TopFeed.Infrastructure.Sources.Common;

namespace TopFeed.Infrastructure.Sources.VCenter;

/// <summary>Placement of a host: MoRef, display name and cluster name.</summary>
public sealed record VCenterHostRef(string MoRef, string Name, string? Cluster);

/// <summary>
/// What VMware Tools says about the network inside a VM: <c>/guest/networking/interfaces</c> and <c>/guest/networking/routes</c>;
/// null what could not be read.
/// </summary>
public sealed record VCenterGuestNetwork(JsonElement? Interfaces, JsonElement? Routes);

/// <summary>Maps vSphere Automation REST payloads to <see cref="SourceRecord"/>s.</summary>
public static partial class VCenterMapper
{
    public const string EsxiOsName = "VMware ESXi";
    public const string VmManufacturer = "VMware, Inc.";

    /// <summary>ESXi host from <c>GET /api/vcenter/host</c> summary. RecordId = MoRef, no parent.</summary>
    public static SourceRecord Host(string integrationId, JsonElement summary, string? cluster, HostHardware? hardware, DateTimeOffset now)
    {
        var moref = summary.Str("host") ?? throw new ArgumentException("host summary without 'host'");
        var name = summary.Str("name");
        var connected = string.Equals(summary.Str("connection_state"), "CONNECTED", StringComparison.OrdinalIgnoreCase);
        var lastSeen = connected ? now : (DateTimeOffset?)null;
        var fields = new FieldBag(lastSeen)
            .Set(FieldKeys.Hostname, name)
            .Set(FieldKeys.ServerRole, "hypervisor")
            .Set(FieldKeys.ServerType, "bare_metal")
            .Set(FieldKeys.IsVirtual, false)
            .Set(FieldKeys.OsName, EsxiOsName)
            .Set(FieldKeys.OsFamily, nameof(OsFamily.Esxi))
            .Set(FieldKeys.Cluster, cluster)
            .Set(FieldKeys.PowerState, PowerState(summary.Str("power_state")))
            .Set(FieldKeys.Manufacturer, hardware?.Vendor)
            .Set(FieldKeys.Model, hardware?.Model)
            .Set(FieldKeys.Serial, hardware?.Serial);
        return new SourceRecord
        {
            Source = SourceKind.VCenter,
            IntegrationId = integrationId,
            RecordId = moref,
            LastSeen = lastSeen,
            Ids = new Identifiers
            {
                Hostname = name,
                Serial = hardware?.Serial,
                Manufacturer = hardware?.Vendor,
                SmbiosUuid = UuidNormalizer.Normalize(hardware?.Uuid),
            },
            Fields = fields.Build(),
        };
    }

    /// <summary>
    /// VM from <c>GET /api/vcenter/vm/{vm}</c> plus optional <c>/guest/identity</c>. RecordId = instance UUID,
    /// <c>/guest/local-filesystem</c> and <paramref name="network"/> (all from VMware Tools). ParentRecordId = host MoRef. Returns null when the VM has no instance UUID (cannot be identified stably).
    /// </summary>
    public static SourceRecord? Vm(string integrationId, JsonElement info, JsonElement? guest, JsonElement? fileSystems, VCenterHostRef host, DateTimeOffset now,
        VCenterGuestNetwork? network = null, IReadOnlyDictionary<string, string>? networkNames = null)
    {
        var identity = info.Prop("identity");
        var instanceUuid = UuidNormalizer.Normalize(identity?.Str("instance_uuid"));
        if (instanceUuid is null) return null;
        var biosUuid = UuidNormalizer.Normalize(identity?.Str("bios_uuid"));

        var power = PowerState(info.Str("power_state"));
        var lastSeen = power == "powered_on" ? now : (DateTimeOffset?)null;
        var guestHost = guest?.Str("host_name");
        var guestOs = guest?.Prop("full_name")?.Str("default_message") ?? guest?.Str("full_name");
        var osName = guestOs ?? info.Str("guest_OS");
        var ip = guest?.Str("ip_address");

        var adapters = Adapters(info, network, networkNames, ip);

        var fields = new FieldBag(lastSeen)
            .Set(FieldKeys.Hostname, guestHost)
            .Set(FieldKeys.PowerState, power)
            .Set(FieldKeys.Cluster, host.Cluster)
            .Set(FieldKeys.HypervisorHost, host.Name)
            .Set(FieldKeys.OsName, osName)
            .Set(FieldKeys.RamMb, info.Prop("memory")?.Long("size_MiB"))
            .Set(FieldKeys.CpuCores, info.Prop("cpu")?.Long("count"))
            .Set(FieldKeys.IsVirtual, true)
            // Not for Windows 10, 11 and other versions for workstations: those are computers.
            .Set(FieldKeys.ServerType, OsNormalizer.IsWindowsClient(osName) ? null : "virtual")
            .Set(FieldKeys.Manufacturer, VmManufacturer)
            .Set(FieldKeys.IpAddress, ip)
            .Set(FieldKeys.VmName, info.Str("name") ?? identity?.Str("name"));

        return new SourceRecord
        {
            Source = SourceKind.VCenter,
            IntegrationId = integrationId,
            RecordId = instanceUuid,
            ParentRecordId = host.MoRef,
            LastSeen = lastSeen,
            Ids = new Identifiers
            {
                SmbiosUuid = biosUuid,
                VCenterVmInstanceUuid = instanceUuid,
                Hostname = guestHost,
                Manufacturer = VmManufacturer,
                Serial = VmSerial(biosUuid),
            },
            Fields = fields.Build(),
            Adapters = adapters,
            Drives = Drives(info, fileSystems),
            // Off, or VMware Tools did not answer: the volumes read before stay.
            UnreadFields = [.. fileSystems is null ? new[] { SourceRecord.UnreadDriveVolumes } : [], .. network is { Interfaces: not null, Routes: not null } ? Array.Empty<string>() : [SourceRecord.UnreadAdapterDetails]],
        };
    }

    /// <summary>
    /// The virtual network adapters, with what VMware Tools knows about them in the guest. Only the adapters vCenter itself
    /// gave the VM: others the guest has (of Hyper-V or VMware Workstation inside it) have addresses that occur on many
    /// computers and must not identify this one.
    /// </summary>
    private static List<NetworkAdapter> Adapters(JsonElement info, VCenterGuestNetwork? network, IReadOnlyDictionary<string, string>? networkNames, string? mainIp)
    {
        var interfaces = Items(network?.Interfaces).ToList();
        // A route names its interface by the position in the list of interfaces.
        var gateways = Items(network?.Routes)
            .Where(r => r.Long("prefix_length") == 0 && r.Str("network") is "0.0.0.0" or "::" && r.Str("gateway_address") is not (null or "0.0.0.0" or "::"))
            .ToLookup(r => r.Long("interface_index") ?? -1, r => r.Str("gateway_address")!);
        var adapters = new List<NetworkAdapter>();
        foreach (var nic in Map(info.Prop("nics")).OrderBy(n => n.Key.Length).ThenBy(n => n.Key, StringComparer.Ordinal).Select(n => n.Value))
        {
            if (nic.Str("mac_address") is not { } mac) continue;
            var normalized = MacAddressNormalizer.Normalize(mac);
            // A team of adapters in the guest has the address of one of them: more than one interface is possible.
            var own = interfaces.Select((e, i) => (Interface: e, Index: (long)i))
                .Where(x => normalized is not null && MacAddressNormalizer.Normalize(x.Interface.Str("mac_address")) == normalized).ToList();
            var dhcp = own.Select(x => x.Interface.Prop("ip")?.Prop("dhcp")?.Bool("ipv4_enabled")).Where(d => d is not null).ToList();
            var backing = nic.Prop("backing");
            var label = nic.Str("label");
            var type = nic.Str("type");
            adapters.Add(new NetworkAdapter(mac, AdapterType.Virtual, BusType.Virtual, IsPhysical: false,
                Description: label is null ? type ?? "vNIC" : type is null ? label : $"{label} ({type})",
                IpAddresses: Values(own.SelectMany(x => x.Interface.Prop("ip") is { } c ? c.Array("ip_addresses").Select(a => a.Str("ip_address")) : [])
                    // In a fixed order (the guest's own can change), the VM's main address first.
                    .OrderBy(a => a == mainIp ? 0 : 1).ThenBy(a => a?.Contains(':')).ThenBy(a => a, StringComparer.Ordinal), 16),
                Gateways: Values(own.SelectMany(x => gateways[x.Index]), 8),
                DnsServers: Values(own.SelectMany(x => x.Interface.Prop("dns") is { } c ? Strings(c.Prop("ip_addresses")) : []), 8),
                Dhcp: dhcp.Count == 0 ? null : dhcp.Contains(true),
                // A standard port group comes with its name, a distributed one only with its ID.
                Network: backing?.Str("network_name") ?? (backing?.Str("network") is { } id ? networkNames?.GetValueOrDefault(id) : null)));
        }
        return adapters;

        // Link-local addresses and the placeholder DNS servers of Windows say nothing; the push agent leaves them out too.
        static IReadOnlyList<string>? Values(IEnumerable<string?> values, int max) =>
            values.OfType<string>().Where(v => v.Length > 0 && !v.StartsWith("fe80", StringComparison.OrdinalIgnoreCase) && !v.StartsWith("fec0:", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(max).ToList() is { Count: > 0 } list ? list : null;
        static IEnumerable<JsonElement> Items(JsonElement? list) => list is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray() : [];
        static IEnumerable<string?> Strings(JsonElement? list) => Items(list).Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString());
    }

    /// <summary>
    /// Serial the guest sees in SMBIOS for a VMware VM: "VMware-" + BIOS UUID bytes in display order
    /// ("VMware-42 1a 2b 3c 4d 5e 6f 70-81 92 a3 b4 c5 d6 e7 f8"). Lets the serial step match too.
    /// </summary>
    public static string? VmSerial(string? biosUuid)
    {
        if (biosUuid is null) return null;
        var hex = biosUuid.Replace("-", "");
        string Bytes(int from) => string.Join(' ', Enumerable.Range(from, 8).Select(i => hex.Substring(i * 2, 2)));
        return $"VMware-{Bytes(0)}-{Bytes(8)}";
    }

    /// <summary>The record with the notes of its virtual machine as description. Notes that could not be read leave the stored ones.</summary>
    public static SourceRecord WithNotes(SourceRecord r, bool read, string? notes)
    {
        if (!read) return r with { UnreadFields = [.. r.UnreadFields, FieldKeys.Description] };
        var text = new FieldBag(r.LastSeen).SetText(FieldKeys.Description, notes is null ? null : BackupStamp().Replace(notes, " ")).Build();
        return text.Count == 0 ? r : r with { Fields = r.Fields.Concat(text).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal) };
    }

    /// <summary>
    /// What Veeam writes into the notes after every backup when a job is set to do so: "Veeam Backup: Job name: [Daily],
    /// Time: [28.12.2026 02:00:12], Backup host: [vbr01], Backup folder: [D:\Backup]". It says nothing about the machine, and
    /// with its time every virtual machine would be written to TOPdesk after every backup.
    /// </summary>
    [GeneratedRegex(@"Veeam Backup:\s*[A-Za-z][A-Za-z ]*:\s*\[[^\]\r\n]*\](?:\s*,\s*[A-Za-z][A-Za-z ]*:\s*\[[^\]\r\n]*\])*", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 1000)]
    private static partial Regex BackupStamp();

    public static bool IsTemplate(JsonElement info) => info.Bool("template") == true;

    /// <summary><c>/api</c> returns nics as a map keyed by device key; the legacy <c>/rest</c> shape is a key/value list.</summary>
    private static IEnumerable<(string Key, JsonElement Value)> Map(JsonElement? map)
    {
        if (map is { ValueKind: JsonValueKind.Object } o)
        {
            foreach (var p in o.EnumerateObject()) yield return (p.Name, p.Value);
        }
        else if (map is { ValueKind: JsonValueKind.Array } a)
        {
            foreach (var e in a.EnumerateArray()) yield return (e.Str("key") ?? "", e.Prop("value") ?? e);
        }
    }

    /// <summary>
    /// The virtual disks ("Hard disk 1") with the guest's file systems on them. vCenter names the disks of a file system
    /// (<c>mappings</c>); one over several disks, or over none that vCenter can tell (dynamic disks), is on none of them.
    /// </summary>
    private static IReadOnlyList<Drive>? Drives(JsonElement info, JsonElement? fileSystems)
    {
        var byDisk = Map(fileSystems)
            .Select(f => (Path: f.Key, Capacity: f.Value.Long("capacity"), Free: f.Value.Long("free_space"),
                Disks: f.Value.Array("mappings").Select(m => m.Str("disk")).OfType<string>().Distinct().ToList()))
            .Where(f => f.Path.Length > 0 && f.Disks.Count == 1 && f.Path is not "/boot" && !f.Path.StartsWith("/boot/", StringComparison.Ordinal))
            // Mounts of the same file system (btrfs subvolumes) report the same numbers: counted once.
            .OrderBy(f => f.Path.Length).ThenBy(f => f.Path, StringComparer.Ordinal).DistinctBy(f => (f.Disks[0], f.Capacity, f.Free))
            .ToLookup(f => f.Disks[0], f => new DriveVolume(f.Path.Length == 3 && f.Path.EndsWith(":\\", StringComparison.Ordinal) ? f.Path[..2] : f.Path,
                f.Capacity / (1 << 20), (f.Capacity - f.Free) / (1 << 20)));
        return DriveList.Clean(Map(info.Prop("disks"))
            .OrderBy(d => d.Key.Length).ThenBy(d => d.Key, StringComparer.Ordinal)
            .Select(d => new Drive(d.Value.Str("label") ?? "", null, "virtual", (long?)Math.Round((d.Value.Long("capacity") ?? 0) / (decimal)(1 << 30)),
                byDisk[d.Key].ToList())));
    }

    private static string? PowerState(string? raw) => raw?.ToUpperInvariant() switch
    {
        null => null,
        "POWERED_ON" => "powered_on",
        "POWERED_OFF" => "powered_off",
        "SUSPENDED" => "suspended",
        "STANDBY" => "standby",
        var s => s.ToLowerInvariant(),
    };
}
