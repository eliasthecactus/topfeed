using System.Text.Json;
using TopFeed.Core.Model;
using TopFeed.Core.Normalization;
using TopFeed.Infrastructure.Sources.Common;

namespace TopFeed.Infrastructure.Sources.VCenter;

/// <summary>Placement of a host: MoRef, display name and cluster name.</summary>
public sealed record VCenterHostRef(string MoRef, string Name, string? Cluster);

/// <summary>Maps vSphere Automation REST payloads to <see cref="SourceRecord"/>s.</summary>
public static class VCenterMapper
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
    /// and <c>/guest/local-filesystem</c> (both from VMware Tools). ParentRecordId = host MoRef. Returns null when the VM has no instance UUID (cannot be identified stably).
    /// </summary>
    public static SourceRecord? Vm(string integrationId, JsonElement info, JsonElement? guest, JsonElement? fileSystems, VCenterHostRef host, DateTimeOffset now)
    {
        var identity = info.Prop("identity");
        var instanceUuid = UuidNormalizer.Normalize(identity?.Str("instance_uuid"));
        if (instanceUuid is null) return null;
        var biosUuid = UuidNormalizer.Normalize(identity?.Str("bios_uuid"));

        var power = PowerState(info.Str("power_state"));
        var lastSeen = power == "powered_on" ? now : (DateTimeOffset?)null;
        var guestHost = guest?.Str("host_name");
        var guestOs = guest?.Prop("full_name")?.Str("default_message") ?? guest?.Str("full_name");
        var ip = guest?.Str("ip_address");

        var adapters = Nics(info)
            .Select(n => n.Str("mac_address"))
            .Where(m => m is not null)
            .Select(m => new NetworkAdapter(m!, AdapterType.Virtual, BusType.Virtual, IsPhysical: false, Description: "vNIC",
                IpAddresses: null))
            .ToList();

        var fields = new FieldBag(lastSeen)
            .Set(FieldKeys.Hostname, guestHost)
            .Set(FieldKeys.PowerState, power)
            .Set(FieldKeys.Cluster, host.Cluster)
            .Set(FieldKeys.HypervisorHost, host.Name)
            .Set(FieldKeys.OsName, guestOs ?? info.Str("guest_OS"))
            .Set(FieldKeys.RamMb, info.Prop("memory")?.Long("size_MiB"))
            .Set(FieldKeys.CpuCores, info.Prop("cpu")?.Long("count"))
            .Set(FieldKeys.IsVirtual, true)
            .Set(FieldKeys.ServerType, "virtual")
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
            UnreadFields = fileSystems is null ? [SourceRecord.UnreadDriveVolumes] : [],
        };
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

    public static bool IsTemplate(JsonElement info) => info.Bool("template") == true;

    /// <summary><c>/api</c> returns nics as a map keyed by device key; the legacy <c>/rest</c> shape is a key/value list.</summary>
    private static IEnumerable<JsonElement> Nics(JsonElement info) => Map(info.Prop("nics")).Select(e => e.Value);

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
