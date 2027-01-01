using TopFeed.Core.Model;
using TopFeed.Core.Normalization;
using TopFeed.Sources.Fake;
using TopFeed.Sources.Common;

namespace TopFeed.Sources.Fake;

/// <summary>
/// Produces source records from a <see cref="FakeFleet"/> with the quirks of the real APIs (AD without hardware IDs,
/// Falcon with one unclassified MAC, Intune without serial for personal devices, Splashtop hostname + OS only).
/// </summary>
public sealed class FakeSourceAdapter(IntegrationType type, FakeFleet fleet) : ISourceAdapter
{
    public IntegrationType Type => type;
    public IReadOnlyList<SettingDescriptor> Settings => [];

    public Task<SourceFetchResult> FetchAsync(IntegrationConfig config, CancellationToken ct)
    {
        var id = config.IntegrationIdOrKind();
        var result = SourceFetchResult.Complete(Records(fleet, type, id));
        return Task.FromResult(type == IntegrationType.ActiveDirectory && config.Flag(ActiveDirectory.ActiveDirectoryAdapter.ReadDns, false) ? result with { Dns = new(FakeDns.Zones(fleet), IsComplete: true) } : result);
    }

    public Task<ConnectionTestResult> TestAsync(IntegrationConfig config, CancellationToken ct) =>
        Task.FromResult(new ConnectionTestResult(true, $"Fake {type}: {Records(fleet, type, "test").Count} records."));

    public static IReadOnlyList<SourceRecord> Records(FakeFleet fleet, IntegrationType type, string integrationId = "") => type switch
    {
        IntegrationType.ActiveDirectory => fleet.Devices.Where(d => d.InAd).Select(d => Ad(fleet, d, integrationId)).ToList(),
        IntegrationType.Intune => fleet.Devices.Where(d => d.InIntune).Select(d => Intune(fleet, d, integrationId)).ToList(),
        IntegrationType.CrowdStrike => fleet.Devices.Where(d => d.InFalcon).Select(d => Falcon(fleet, d, integrationId)).ToList(),
        IntegrationType.Splashtop => fleet.Devices.Where(d => d.InSplashtop).Select(d => Splashtop(fleet, d, integrationId)).ToList(),
        IntegrationType.VCenter => VCenter(fleet, integrationId),
        IntegrationType.SentinelOne => fleet.Devices.Where(InSentinelOne).Select(d => SentinelOne(fleet, d, integrationId)).ToList(),
        IntegrationType.TenableOt => TenableOt(fleet, integrationId),
        IntegrationType.Azure => fleet.Devices.Where(d => d.InAzure).Select(d => Azure(fleet, d, integrationId)).ToList(),
        IntegrationType.PushAgent => PushRecords(fleet),
        _ => [],
    };

    /// <summary>Host record ID of an ESXi host in the fake vCenter.</summary>
    public static string HostMoRef(FakeDevice host) => $"host-{1000 + host.Index}";

    private static DateTimeOffset LastSeen(FakeFleet f, FakeDevice d, int lagDays = 0) => f.Now.AddDays(-(d.DaysSinceSeen + lagDays));

    private static SourceRecord Ad(FakeFleet f, FakeDevice d, string integrationId)
    {
        // lastLogonTimestamp replication lag: AD sees activity a few days late.
        var seen = LastSeen(f, d, lagDays: d.Index % 10);
        var fqdn = $"{d.Hostname}.{d.Domain}";
        return new SourceRecord
        {
            Source = SourceKind.ActiveDirectory,
            IntegrationId = integrationId,
            RecordId = d.DirectoryId,
            LastSeen = seen,
            Ids = new Identifiers { AdObjectGuid = d.DirectoryId, Hostname = fqdn },
            Fields = new FieldBag(seen)
                .Set(FieldKeys.Hostname, fqdn)
                .Set(FieldKeys.OsName, d.OsName.Replace("Microsoft ", "", StringComparison.Ordinal))
                .Set(FieldKeys.OsVersion, d.OsVersion)
                .Set(FieldKeys.Domain, d.Domain)
                .Set(FieldKeys.OuPath, d.OuPath)
                .Set(FieldKeys.Description, d.Kind is FakeKind.VirtualServer or FakeKind.BareMetalServer ? $"Application server {d.Index}" : d.Index % 3 == 0 ? $"Workplace {d.Index}, managed by IT" : null)
                .Build(),
            Disabled = d.AdDisabled ? new DisableSignal("computer account disabled in AD", f.Now.AddDays(-30)) : null,
        };
    }

    private static SourceRecord Intune(FakeFleet f, FakeDevice d, string integrationId)
    {
        var seen = LastSeen(f, d);
        var personal = d.PersonalPhone;
        var serial = personal ? null : d.Serial;
        var wifi = d.Macs.Where(m => m.Type == "wifi").Select(m => new NetworkAdapter(m.Mac, AdapterType.Wifi, Description: "Wi-Fi")).Take(1).ToList();
        return new SourceRecord
        {
            Source = SourceKind.Intune,
            IntegrationId = integrationId,
            RecordId = d.IntuneId,
            LastSeen = seen,
            Ownership = personal ? Ownership.Personal : Ownership.Corporate,
            Ids = new Identifiers
            {
                Serial = serial,
                Manufacturer = d.Manufacturer,
                Hostname = d.Hostname,
                IntuneDeviceId = d.IntuneId,
                EntraDeviceId = d.Kind is FakeKind.Phone or FakeKind.Tablet ? null : d.DirectoryId,
            },
            Fields = new FieldBag(seen)
                .Set(FieldKeys.Hostname, d.Hostname)
                .Set(FieldKeys.Manufacturer, d.Manufacturer)
                .Set(FieldKeys.Model, d.ModelNumber ?? d.Model)
                .Set(FieldKeys.Serial, serial)
                .Set(FieldKeys.OsName, d.Kind is FakeKind.Phone or FakeKind.Tablet ? d.OsName : "Windows")
                .Set(FieldKeys.OsVersion, d.OsVersion)
                .Set(FieldKeys.PrimaryUser, d.User)
                .Set(FieldKeys.ComplianceState, "compliant")
                .Set(FieldKeys.IsEncrypted, d.Kind is not (FakeKind.Phone or FakeKind.Tablet) ? true : null)
                .Set(FieldKeys.RiskLevel, (d.Index % 12) switch { 0 => "high", 1 or 2 => "medium", 3 or 4 or 5 => "low", _ => "secured" })
                // No device type and no form factor: Microsoft Graph v1.0 does not deliver them, so a tablet shows only in its model.
                .Build(),
            Adapters = wifi,
        };
    }

    private static SourceRecord Falcon(FakeFleet f, FakeDevice d, string integrationId)
    {
        var seen = LastSeen(f, d);
        var mac = d.Macs.FirstOrDefault();
        return new SourceRecord
        {
            Source = SourceKind.CrowdStrike,
            IntegrationId = integrationId,
            RecordId = d.FalconAid,
            LastSeen = seen,
            Ids = new Identifiers { Serial = d.Serial, Manufacturer = d.Manufacturer, Hostname = d.Hostname, FalconAid = d.FalconAid },
            Fields = new FieldBag(seen)
                .Set(FieldKeys.Hostname, d.Hostname)
                .Set(FieldKeys.Serial, d.Serial)
                .Set(FieldKeys.Manufacturer, d.Manufacturer)
                .Set(FieldKeys.Model, d.ModelNumber ?? d.Model)
                .Set(FieldKeys.OsName, OsNames.Read(d.OsName, d.OsVersion) is { } os ? os.System.StartsWith("Windows", StringComparison.Ordinal) ? os.Short : OsNames.WithVersion(os, d.OsVersion) : null)
                .Set(FieldKeys.Domain, d.Domain)
                .Set(FieldKeys.OuPath, d.OuPath)
                .Set(FieldKeys.IpAddress, d.Ip)
                .Set(FieldKeys.ZeroTrustScore, 40L + d.Index * 7 % 60)
                .Build(),
            Adapters = mac.Mac is null ? [] : [new NetworkAdapter(mac.Mac, IpAddresses: d.Ip is null ? null : [d.Ip])],
        };
    }

    private static SourceRecord Splashtop(FakeFleet f, FakeDevice d, string integrationId)
    {
        var seen = LastSeen(f, d);
        return new SourceRecord
        {
            Source = SourceKind.Splashtop,
            IntegrationId = integrationId,
            RecordId = d.SplashtopId,
            LastSeen = seen,
            Ids = new Identifiers { SplashtopId = d.SplashtopId, Hostname = d.Hostname },
            Fields = new FieldBag(seen).Set(FieldKeys.Hostname, d.Hostname).Set(FieldKeys.OsName, d.OsName).Build(),
        };
    }

    private static List<SourceRecord> VCenter(FakeFleet f, string integrationId)
    {
        var result = new List<SourceRecord>();
        var hosts = f.Devices.Where(d => d.InVCenter && d.Kind == FakeKind.Hypervisor).ToDictionary(d => d.Index);
        foreach (var h in hosts.Values)
        {
            result.Add(new SourceRecord
            {
                Source = SourceKind.VCenter,
                IntegrationId = integrationId,
                RecordId = HostMoRef(h),
                LastSeen = f.Now,
                Ids = new Identifiers { Hostname = h.Hostname, Serial = h.Serial, Manufacturer = h.Manufacturer, SmbiosUuid = h.SmbiosUuid },
                Fields = new FieldBag(f.Now)
                    .Set(FieldKeys.Hostname, h.Hostname)
                    .Set(FieldKeys.ServerRole, "hypervisor")
                    .Set(FieldKeys.ServerType, "bare_metal")
                    .Set(FieldKeys.IsVirtual, false)
                    .Set(FieldKeys.OsName, "VMware ESXi")
                    .Set(FieldKeys.OsVersion, h.OsVersion)
                    .Set(FieldKeys.Cluster, h.Cluster)
                    .Set(FieldKeys.Manufacturer, h.Manufacturer)
                    .Set(FieldKeys.Model, h.Model)
                    .Set(FieldKeys.Serial, h.Serial)
                    .Set(FieldKeys.PowerState, "powered_on")
                    .Build(),
            });
        }
        foreach (var vm in f.Devices.Where(d => d.InVCenter && d.Kind == FakeKind.VirtualServer && d.HostIndex is not null && d.VmInstanceUuid is not null))
        {
            if (!hosts.TryGetValue(vm.HostIndex!.Value, out var host)) continue;
            var poweredOn = vm.DaysSinceSeen == 0;
            DateTimeOffset? seen = poweredOn ? f.Now : null;
            result.Add(new SourceRecord
            {
                Source = SourceKind.VCenter,
                IntegrationId = integrationId,
                RecordId = vm.VmInstanceUuid!,
                ParentRecordId = HostMoRef(host),
                LastSeen = seen,
                Ids = new Identifiers
                {
                    SmbiosUuid = vm.SmbiosUuid,
                    VCenterVmInstanceUuid = vm.VmInstanceUuid,
                    Hostname = poweredOn && !vm.NoVmwareTools ? vm.Hostname : null,
                    Manufacturer = vm.Manufacturer,
                    Serial = vm.Serial,
                },
                Fields = new FieldBag(seen)
                    .Set(FieldKeys.Hostname, poweredOn && !vm.NoVmwareTools ? vm.Hostname : null)
                    .Set(FieldKeys.PowerState, poweredOn ? "powered_on" : "powered_off")
                    .Set(FieldKeys.Cluster, vm.Cluster)
                    .Set(FieldKeys.VmName, vm.Hostname)
                    .Set(FieldKeys.HypervisorHost, host.Hostname)
                    .Set(FieldKeys.OsName, vm.VmwareOsName)
                    .Set(FieldKeys.RamMb, vm.RamMb)
                    .Set(FieldKeys.CpuCores, 4L)
                    .Set(FieldKeys.IsVirtual, true)
                    .Set(FieldKeys.ServerType, "virtual")
                    .Set(FieldKeys.Manufacturer, vm.Manufacturer)
                    .Set(FieldKeys.IpAddress, poweredOn ? vm.Ip : null)
                    .Set(FieldKeys.Description, vm.Index % 4 != 0 ? $"Maintenance window Sunday 02:00, owner team {vm.Index % 5 + 1}" : null)
                    .Build(),
                Adapters = vm.Macs.Select((m, i) => new NetworkAdapter(m.Mac, AdapterType.Virtual, BusType.Virtual, IsPhysical: false, Description: $"Network adapter {i + 1} (VMXNET3)",
                    IpAddresses: i == 0 && vm.Ip is not null ? [vm.Ip] : null, Gateways: i == 0 && vm.Ip is not null ? [vm.Ip[..vm.Ip.LastIndexOf('.')] + ".1"] : null,
                    DnsServers: i == 0 ? ["10.10.0.10", "10.10.0.11"] : null, Dhcp: i == 0 ? false : null, Network: "VLAN 110 Servers")).ToList(),
            });
        }
        return result;
    }

    private static SourceRecord Azure(FakeFleet f, FakeDevice d, string integrationId)
    {
        var running = d.DaysSinceSeen == 0;
        DateTimeOffset? seen = running ? f.Now : null;
        return new SourceRecord
        {
            Source = SourceKind.Azure,
            IntegrationId = integrationId,
            RecordId = d.SmbiosUuid,
            LastSeen = seen,
            Ids = new Identifiers { SmbiosUuid = d.SmbiosUuid, Hostname = d.Hostname, Manufacturer = d.Manufacturer },
            Fields = new FieldBag(seen)
                .Set(FieldKeys.Hostname, d.Hostname)
                .Set(FieldKeys.OsName, d.OsName)
                .Set(FieldKeys.OsVersion, d.OsVersion)
                .Set(FieldKeys.OsFamily, OsNormalizer.Family(d.OsName).ToString())
                .Set(FieldKeys.Manufacturer, d.Manufacturer)
                .Set(FieldKeys.Model, d.Model)
                .Set(FieldKeys.IsVirtual, true)
                .Set(FieldKeys.ServerType, "virtual")
                .Set(FieldKeys.PowerState, running ? "powered_on" : "powered_off")
                .Set(FieldKeys.IpAddress, d.Ip)
                .Set(FieldKeys.VmName, "vm-" + d.Hostname)
                .Set(FieldKeys.AzureVmSize, d.AzureVmSize)
                .Set(FieldKeys.AzureRegion, "switzerlandnorth")
                .Set(FieldKeys.AzureResourceGroup, "rg-servers")
                .Set(FieldKeys.AzureSubscription, "Production")
                .Set(FieldKeys.AzureResourceId, $"/subscriptions/00000000-0000-0000-0000-000000000001/resourceGroups/rg-servers/providers/Microsoft.Compute/virtualMachines/vm-{d.Hostname}")
                .Set("custom_azure_tag_costcenter", "4100")
                .Build(),
            Adapters = d.Macs.Select(m => new NetworkAdapter(m.Mac, AdapterType.Virtual, BusType.Virtual, IsPhysical: false, Description: "Azure network interface",
                IpAddresses: d.Ip is null ? null : [d.Ip])).ToList(),
        };
    }

    /// <summary>As if a move from CrowdStrike to SentinelOne had begun: every fourth device with a Falcon sensor has both.</summary>
    private static bool InSentinelOne(FakeDevice d) => d.InFalcon && d.Index % 4 == 0;

    private static SourceRecord SentinelOne(FakeFleet f, FakeDevice d, string integrationId)
    {
        var seen = LastSeen(f, d);
        return new SourceRecord
        {
            Source = SourceKind.SentinelOne,
            IntegrationId = integrationId,
            RecordId = $"18{d.Index:D17}",
            LastSeen = seen,
            Ids = new Identifiers { Serial = d.Serial, Manufacturer = d.Manufacturer, Hostname = d.Hostname },
            Fields = new FieldBag(seen)
                .Set(FieldKeys.Hostname, d.Hostname)
                .Set(FieldKeys.Serial, d.Serial)
                .Set(FieldKeys.Manufacturer, d.Manufacturer)
                .Set(FieldKeys.Model, d.ModelNumber ?? d.Model)
                .Set(FieldKeys.OsName, d.OsName)
                .Set(FieldKeys.RamMb, d.RamMb)
                .Set(FieldKeys.Domain, d.Domain)
                .Set(FieldKeys.IpAddress, d.Ip)
                .Set("s1_site", "Default site")
                .Build(),
            Adapters = d.Macs.Select(m => new NetworkAdapter(m.Mac, Description: m.Type == "wifi" ? "Wi-Fi" : "Ethernet")).ToList(),
        };
    }

    /// <summary>An invented hydropower station: devices TOPdesk does not know, plus one server of the fleet seen on the network.</summary>
    private static List<SourceRecord> TenableOt(FakeFleet f, string integrationId)
    {
        SourceRecord Asset(int n, string name, string vendor, string model, string? serial, string type, string deviceType, string level, string? firmware, string? os = null, string? mac = null, string? ip = null)
        {
            var seen = f.Now.AddHours(-n);
            return new SourceRecord
            {
                Source = SourceKind.TenableOt,
                IntegrationId = integrationId,
                RecordId = $"00000000-0000-0000-0007-{n:D12}",
                LastSeen = seen,
                Ids = new Identifiers { Serial = serial, Manufacturer = vendor, Hostname = name },
                Fields = new FieldBag(seen)
                    .Set(FieldKeys.Hostname, name)
                    .Set(FieldKeys.Serial, serial)
                    .Set(FieldKeys.Manufacturer, vendor)
                    .Set(FieldKeys.Model, model)
                    .Set(FieldKeys.OsName, os)
                    .Set(FieldKeys.FirmwareVersion, firmware)
                    .Set(FieldKeys.IpAddress, ip ?? $"10.90.1.{10 + n}")
                    .Set(FieldKeys.DeviceType, deviceType)
                    .Set(FieldKeys.OtAssetType, type)
                    .Set(FieldKeys.PurdueLevel, level)
                    .Set(FieldKeys.Criticality, level == "1" ? "high" : "medium")
                    .Set(FieldKeys.RiskScore, (n * 23 % 80 + 10).ToString())
                    .Set(FieldKeys.Location, "Power station 1")
                    .Build(),
                Adapters = [new NetworkAdapter(mac ?? $"28:63:36:00:01:{n:X2}", IpAddresses: [ip ?? $"10.90.1.{10 + n}"])],
            };
        }
        List<SourceRecord> result =
        [
            Asset(1, "PLC-TURBINE-1", "Siemens", "SIMATIC S7-1500 CPU 1516-3", "S C-N4DU10012021", "Plc", "ot", "1", "2.9.4"),
            Asset(2, "PLC-TURBINE-2", "Siemens", "SIMATIC S7-1500 CPU 1516-3", "S C-N4DU10022021", "Plc", "ot", "1", "2.9.4"),
            Asset(3, "RTU-GATE-1", "ABB", "RTU560", "ABB0560113377", "Rtu", "ot", "1", "13.2.1"),
            Asset(4, "HMI-CONTROL-1", "Siemens", "SIMATIC HMI TP1500 Comfort", "S LBK8307125", "Hmi", "ot", "2", "17.0.0"),
            Asset(5, "SW-OT-01", "Cisco", "IE-3400-8T2S", "FOC2517X0AB", "IndustrialSwitch", "network", "2", "17.9.4"),
            Asset(6, "UPS-CONTROL-1", "APC", "Smart-UPS SRT 3000", "AS2114290077", "Ups", "iot", "2", "15.0"),
        ];
        if (f.Devices.FirstOrDefault(d => d.Kind == FakeKind.VirtualServer && d.DaysSinceSeen == 0 && d.Macs.Count > 0) is { } server)
            result.Add(Asset(7, server.Hostname, server.Manufacturer, server.Model, null, "Server", "server", "3", null, server.OsName, server.Macs[0].Mac, server.Ip));
        return result;
    }

    /// <summary>Every third computer has a second drive that is not encrypted; every seventh is nearly full.</summary>
    private static IReadOnlyList<Drive>? Drives(FakeDevice d, bool isVm)
    {
        if (d.DiskGb <= 0) return null;
        DriveVolume Volume(string name, long gb, int used, bool? encrypted) => new(name, gb * 1000, gb * 10 * used, encrypted);
        var computer = d.Kind is FakeKind.Notebook or FakeKind.Desktop;
        var used = d.Index % 7 == 0 ? 94 : 30 + d.Index * 13 % 50;
        if (!computer) return DriveList.Clean([new("Disk 0", isVm ? "VMware Virtual disk" : "RAID controller", isVm ? "virtual" : "ssd", d.DiskGb, [Volume("C:", d.DiskGb, used, false)])]);
        List<Drive> drives = [new("Disk 0", "NVMe SSD 9A1", "nvme", d.DiskGb - 35, [Volume("C:", d.DiskGb - 40, used, true)])];
        if (d.Index % 3 == 0) drives.Add(new("Disk 1", "ST1000LM035", "hdd", 932, [Volume("D:", 930, 12, false)]));
        return DriveList.Clean(drives);
    }

    /// <summary>Push agent payloads (as the ingest API would produce them) for every device with an agent.</summary>
    public static IReadOnlyList<SourceRecord> PushRecords(FakeFleet fleet) =>
        fleet.Devices.Where(d => d.HasAgent).Select(d => Push(fleet, d)).ToList();

    private static SourceRecord Push(FakeFleet f, FakeDevice d)
    {
        var seen = LastSeen(f, d);
        var isVm = d.Kind == FakeKind.VirtualServer;
        var adapters = d.Macs.Select(m => m.Type switch
        {
            "ethernet" => new NetworkAdapter(m.Mac, AdapterType.Ethernet, BusType.Pci, IsPhysical: true, Description: "Intel Ethernet Connection", IpAddresses: d.Ip is null ? null : [d.Ip]),
            "wifi" => new NetworkAdapter(m.Mac, AdapterType.Wifi, BusType.Pci, IsPhysical: true, Description: "Intel Wi-Fi 6E AX211"),
            _ => new NetworkAdapter(m.Mac, AdapterType.Virtual, BusType.Virtual, IsPhysical: false, Description: "vmxnet3 Ethernet Adapter", IpAddresses: d.Ip is null ? null : [d.Ip]),
        }).ToList();
        var access = Access(f, d, seen);
        var fields = new FieldBag(seen);
        foreach (var (key, value) in access?.Fields() ?? []) fields.Set(key, value);
        return new SourceRecord
        {
            Source = SourceKind.PushAgent,
            IntegrationId = "PushAgent",
            RecordId = d.AgentId,
            LastSeen = seen,
            Ids = new Identifiers
            {
                Serial = d.Serial,
                Manufacturer = d.Manufacturer,
                SmbiosUuid = d.SmbiosUuid,
                Hostname = d.Hostname,
                AgentId = d.AgentId,
                EntraDeviceId = d.InAd || d.InIntune ? d.DirectoryId : null,
                AdObjectGuid = d.InAd ? d.DirectoryId : null,
                IntuneDeviceId = d.InIntune ? d.IntuneId : null,
                FalconAid = d.InFalcon ? d.FalconAid : null,
                SplashtopId = d.InSplashtop ? d.SplashtopId : null,
            },
            Fields = fields
                .Set(FieldKeys.Hostname, d.Hostname)
                .Set(FieldKeys.Manufacturer, d.Manufacturer)
                .Set(FieldKeys.Model, d.Model)
                .Set(FieldKeys.Serial, d.Serial)
                .Set(FieldKeys.OsName, d.OsName)
                .Set(FieldKeys.OsVersion, d.OsVersion)
                .Set(FieldKeys.Cpu, d.Cpu)
                .Set(FieldKeys.RamMb, d.RamMb)
                .Set(FieldKeys.DiskTotalGb, d.DiskGb)
                .Set(FieldKeys.Domain, d.Domain)
                .Set(FieldKeys.LastLoggedOnUser, d.User)
                .Set(FieldKeys.IpAddress, d.Ip)
                .Set(FieldKeys.IsVirtual, isVm)
                .Set(FieldKeys.ChassisType, d.Kind switch { FakeKind.Notebook => "notebook", FakeKind.Desktop => "desktop", FakeKind.VirtualServer => "other", _ => "rack" })
                // The objects as the agent sends them.
                .Set(FieldKeys.BitLocker, d.Kind is FakeKind.Notebook or FakeKind.Desktop ? """{"os_volume":"on","method":"XtsAes256","protectors":["tpm","recoverypassword"]}""" : null)
                .Set(FieldKeys.SecureBoot, isVm ? "unsupported" : d.Index % 11 == 4 ? "disabled" : "enabled")
                .Set(FieldKeys.Tpm, isVm ? """{"present":false,"version":null,"enabled":false,"activated":false}""" : """{"present":true,"version":"2.0","enabled":true,"activated":true}""")
                // Some makers' BIOS says nothing, as on real devices.
                .Set(FieldKeys.BiosPassword, d.Kind is not (FakeKind.Notebook or FakeKind.Desktop) || d.Index % 9 == 5 ? null
                    : $$"""{"admin":"{{(d.Index % 5 == 2 ? "not_set" : "set")}}","poweron":"{{(d.Index % 13 == 3 ? "set" : "not_set")}}","method":"hp_wmi"}""")
                // What an own script in custom.d could send (see the Fields page).
                .Set("custom_risk_score", d.Kind is FakeKind.Notebook or FakeKind.Desktop ? (d.Index * 37 % 100).ToString() : null)
                .Build(),
            Adapters = adapters,
            Drives = Drives(d, isVm),
            Software = new SoftwareReport(d.Software.Select(s => new SoftwareItem(s.Name, s.Version, s.Publisher, InstalledOn: InstalledOn(f, d, s.Name))).ToList(), IsComplete: true),
            Access = access,
        };
    }

    /// <summary>A made-up day within the last year. Notepad++ gives none, as some setup programs do.</summary>
    private static DateOnly? InstalledOn(FakeFleet f, FakeDevice d, string name) =>
        name.StartsWith("Notepad++", StringComparison.Ordinal) ? null : DateOnly.FromDateTime(f.Now.UtcDateTime).AddDays(-(d.Index * 7 + name.Length * 13) % 360 - 1);

    /// <summary>
    /// Accounts and access as agent 1.8 reports them with -CollectAccess, on most devices with an agent (every seventh
    /// sends none, as if installed without it). Made-up names and keys only.
    /// </summary>
    private static AccessReport? Access(FakeFleet f, FakeDevice d, DateTimeOffset seen)
    {
        if (d.Index % 7 == 3) return null;
        var user = d.User?.Split('@')[0];
        var key = $"SHA256:{Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("demo-key-" + d.Index % 4))).TrimEnd('=')}";
        if (OsNormalizer.Family(d.OsName) == OsFamily.Linux)
        {
            var login = d.OsName.StartsWith("Ubuntu", StringComparison.Ordinal) ? "ubuntu" : "admin";
            var sudoers = d.OsName.StartsWith("Ubuntu", StringComparison.Ordinal) || d.OsName.StartsWith("Debian", StringComparison.Ordinal) ? "sudo" : "wheel";
            var passwords = d.Index % 5 == 0;
            return new AccessReport(
                [
                    new LocalAccount("root", "root", true, true, null, f.Now.AddDays(-400), true, "0"),
                    new LocalAccount(login, null, true, true, seen.AddHours(-3), f.Now.AddDays(-90), false, "1000"),
                    new LocalAccount("deploy", "Deployment", true, d.Index % 3 == 0, seen.AddDays(-1), f.Now.AddDays(-30), false, "1001"),
                    new LocalAccount("backup", null, false, false, null, null, null, "1002"),
                ],
                [new LocalGroup(sudoers, true, d.Index % 3 == 0 ? ["deploy", login] : [login])],
                [new UserProfile(login, $"/home/{login}", seen.AddHours(-3), null), new UserProfile("deploy", "/home/deploy", seen.AddDays(-1), null)],
                [
                    new SshKey(login, $"/home/{login}/.ssh/authorized_keys", "ssh-ed25519", 256, key, "ops@example.test", null),
                    new SshKey("deploy", "/home/deploy/.ssh/authorized_keys", "ssh-rsa", 3072, "SHA256:" + new string('A', 20) + d.Index.ToString("000", System.Globalization.CultureInfo.InvariantCulture) + new string('b', 20), "deploy@example.test", "from=\"192.0.2.0/24\""),
                ],
                new RemoteAccess(SshServer: true, SshRunning: true, SshPasswordLogin: passwords, SshRootLogin: passwords ? "yes" : "prohibit-password", SshPort: 22, FirewallEnabled: d.Index % 4 != 0));
        }
        if (!d.OsName.StartsWith("Microsoft Windows", StringComparison.Ordinal)) return null;
        var server = d.OsName.Contains("Server", StringComparison.Ordinal);
        var name = d.Hostname.ToUpperInvariant();
        List<LocalAccount> accounts =
        [
            new("Administrator", null, server, true, server ? seen.AddDays(-12) : null, f.Now.AddDays(-200), true, "S-1-5-21-1000-1000-1000-500"),
            new("Guest", null, false, false, null, null, true, "S-1-5-21-1000-1000-1000-501"),
            new("WDAGUtilityAccount", null, false, false, null, f.Now.AddDays(-300), false, "S-1-5-21-1000-1000-1000-504"),
        ];
        if (!server && d.Index % 6 == 1) accounts.Add(new("support", "Support account", true, true, seen.AddDays(-40), f.Now.AddDays(-500), true, "S-1-5-21-1000-1000-1000-1001"));
        var admins = new List<string> { $"{name}\\Administrator", "CORP\\Domain Admins" };
        if (accounts.Any(a => a.Name == "support")) admins.Add($"{name}\\support");
        if (!server && user is not null && d.Index % 9 == 2) admins.Add($"CORP\\{user}");
        return new AccessReport(accounts,
            [new LocalGroup("Administrators", true, admins), new LocalGroup("Remote Desktop Users", false, server ? ["CORP\\Server Operators"] : [])],
            user is null ? [] : [new UserProfile($"CORP\\{user}", $"C:\\Users\\{user}", seen.AddHours(-2), true)],
            [],
            new RemoteAccess(Rdp: server || d.Index % 8 == 5, RdpNla: !(d.Index % 16 == 5), RdpPort: 3389, SshServer: server && d.Index % 2 == 0, SshRunning: server && d.Index % 2 == 0,
                Winrm: server, FirewallEnabled: d.Index % 10 != 4, FirewallProfilesOff: d.Index % 10 == 4 ? ["Domain"] : null));
    }
}
