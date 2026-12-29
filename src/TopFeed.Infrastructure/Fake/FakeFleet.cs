namespace TopFeed.Infrastructure.Fake;

public enum FakeKind { Notebook, Desktop, Phone, Tablet, Hypervisor, VirtualServer, BareMetalServer }

/// <summary>One simulated physical/virtual machine with the identifiers every tool would see.</summary>
public sealed record FakeDevice
{
    public required int Index { get; init; }
    public required FakeKind Kind { get; init; }
    public required string Hostname { get; init; }
    public required string Manufacturer { get; init; }
    public required string Model { get; init; }
    /// <summary>The number Lenovo gives the model. Windows has it where other manufacturers have the name, so all tools but the agent report it.</summary>
    public string? ModelNumber { get; init; }
    public string? Serial { get; init; }
    public required string SmbiosUuid { get; init; }
    public IReadOnlyList<(string Mac, string Type)> Macs { get; init; } = [];
    public required string OsName { get; init; }
    public required string OsVersion { get; init; }
    /// <summary>What VMware Tools call the system, for a virtual machine in vCenter.</summary>
    public string? VmwareOsName { get; init; }
    /// <summary>A virtual machine without VMware Tools: vCenter knows its name, but no hostname and no address.</summary>
    public bool NoVmwareTools { get; init; }
    public string? User { get; init; }
    public long RamMb { get; init; }
    public long DiskGb { get; init; }
    public string Cpu { get; init; } = "";
    public string? Ip { get; init; }
    public string Domain { get; init; } = "corp.example.ch";
    public string OuPath { get; init; } = "ou=clients,dc=corp,dc=example,dc=ch";

    // Identifiers per tool
    public required string DirectoryId { get; init; }      // AD objectGUID = Entra device ID (hybrid)
    public required string IntuneId { get; init; }
    public required string FalconAid { get; init; }
    public required string SplashtopId { get; init; }
    public required string AgentId { get; init; }
    public string? VmInstanceUuid { get; init; }
    public int? HostIndex { get; init; }                    // VMs: index of the hypervisor device
    public string? Cluster { get; init; }

    // Presence per source
    public bool InTopdesk { get; init; } = true;
    public string TopdeskStatus { get; init; } = "in use";
    public bool InAd { get; init; }
    public bool AdDisabled { get; init; }
    public bool InIntune { get; init; }
    public bool InFalcon { get; init; }
    public bool InSplashtop { get; init; }
    public bool HasAgent { get; init; }
    public bool InVCenter { get; init; }
    /// <summary>A virtual machine in Azure: its size, for example Standard_D2s_v5.</summary>
    public string? AzureVmSize { get; init; }
    public bool InAzure => AzureVmSize is not null;
    public bool PersonalPhone { get; init; }
    public int DaysSinceSeen { get; init; }

    public IReadOnlyList<(string Name, string Version, string Publisher)> Software { get; init; } = [];

    /// <summary>Short description of the simulated situation, shown in demo data.</summary>
    public string Scenario { get; init; } = "normal";
}

/// <summary>
/// Deterministic simulated fleet. Fake source adapters and the fake TOPdesk are both built from the same instance, so a
/// dry run in a demo environment behaves like a real environment including the typical data-quality problems.
/// </summary>
public sealed class FakeFleet
{
    public IReadOnlyList<FakeDevice> Devices { get; }
    public DateTimeOffset Now { get; }

    private FakeFleet(IReadOnlyList<FakeDevice> devices, DateTimeOffset now) { Devices = devices; Now = now; }

    private static readonly Lazy<FakeFleet> DefaultInstance = new(() => Create(seed: 42, clients: 120, now: DateTimeOffset.UtcNow, azureVms: 5));
    public static FakeFleet Default => DefaultInstance.Value;

    public static FakeFleet Create(int seed, int clients, DateTimeOffset now, int azureVms = 0)
    {
        var rnd = new Random(seed);
        var list = new List<FakeDevice>();
        string Guid() { var b = new byte[16]; rnd.NextBytes(b); return new System.Guid(b).ToString(); }
        string Hex(int n) => string.Concat(Enumerable.Range(0, n).Select(_ => "0123456789ABCDEF"[rnd.Next(16)]));
        string Mac(string oui) => $"{oui[..2]}:{oui[2..4]}:{oui[4..6]}:{Hex(2)}:{Hex(2)}:{Hex(2)}";

        (string Name, string Version, string Publisher)[] clientSw =
        [
            ("Google Chrome", "131.0.6778.86", "Google LLC"), ("Mozilla Firefox (x64 de)", "133.0.3", "Mozilla"),
            ("Microsoft 365 Apps for enterprise - de-de", "16.0.18129.20158", "Microsoft Corporation"),
            ("7-Zip 24.08 (x64)", "24.08", "Igor Pavlov"), ("Adobe Acrobat Reader (64-bit)", "24.005.20320", "Adobe Inc."),
            ("Microsoft Visual C++ 2015-2022 Redistributable (x64) - 14.38.33135", "14.38.33135.0", "Microsoft Corporation"),
            ("Zoom Workplace (64-bit)", "6.3.0", "Zoom Video Communications, Inc."), ("Notepad++ (64-bit x64)", "8.7.4", "Notepad++ Team"),
        ];
        (string Name, string Version, string Publisher)[] serverSw =
        [
            ("Microsoft SQL Server 2022 (64-bit)", "16.0.4155.4", "Microsoft Corporation"), ("VMware Tools", "12.4.5", "VMware, Inc."),
            ("CrowdStrike Windows Sensor", "7.19.18913.0", "CrowdStrike, Inc."),
        ];

        var models = new[] { ("HP", "HP EliteBook 840 G9", "5CG"), ("HP", "HP EliteBook 840 G10", "5CD"), ("Dell Inc.", "Latitude 7440", "D"), ("LENOVO", "ThinkPad T14 Gen 4", "PF") };

        // Clients
        for (var i = 0; i < clients; i++)
        {
            var (man, model, prefix) = models[rnd.Next(models.Length)];
            var notebook = i % 5 != 0;
            var host = notebook ? $"nb-{1000 + i}" : $"pc-{1000 + i}";
            var d = new FakeDevice
            {
                Index = list.Count, Kind = notebook ? FakeKind.Notebook : FakeKind.Desktop, Hostname = host,
                Manufacturer = man, Model = model, Serial = (prefix + Hex(7))[..(prefix == "D" ? 7 : prefix.Length + 7)], SmbiosUuid = Guid(), // a service tag of Dell has seven characters
                Macs = notebook ? [(Mac("3C5282"), "ethernet"), (Mac("D8F883"), "wifi")] : [(Mac("ACB57D"), "ethernet")],
                OsName = "Microsoft Windows 11 Enterprise", OsVersion = "10.0.26100.2605", User = $"user{i:000}@example.ch",
                RamMb = rnd.Next(2) == 0 ? 16384 : 32768, DiskGb = 512, Cpu = "Intel Core i7-1265U", Ip = $"10.20.{i / 200}.{i % 200 + 10}",
                DirectoryId = Guid(), IntuneId = Guid(), FalconAid = Hex(32).ToLowerInvariant(), SplashtopId = $"st-{Hex(8)}", AgentId = Guid(),
                InAd = true, InIntune = true, InFalcon = true, InSplashtop = rnd.Next(3) > 0, HasAgent = rnd.Next(10) > 1,
                DaysSinceSeen = rnd.Next(10) == 0 ? rnd.Next(20, 120) : rnd.Next(0, 3),
                Software = clientSw.Where(_ => rnd.Next(4) > 0).ToList(),
            };
            list.Add(d);
        }

        // Data-quality scenarios on top of the normal clients
        list[3] = list[3] with { InTopdesk = false, Scenario = "unknown device: not in TOPdesk" };
        list[4] = list[4] with { Serial = "To be filled by O.E.M.", HasAgent = true, Scenario = "dummy serial: matched via anchor/MAC" };
        list[5] = list[5] with { TopdeskStatus = "archived", InAd = true, AdDisabled = true, InIntune = false, InFalcon = false, InSplashtop = true, HasAgent = false, DaysSinceSeen = 1, Scenario = "ghost: archived in TOPdesk, still in Splashtop" };
        list[6] = list[6] with { InAd = false, InIntune = false, InFalcon = false, InSplashtop = false, HasAgent = false, Scenario = "TOPdesk only: no source" };
        list[7] = list[7] with { DaysSinceSeen = 95, Scenario = "inactive for 95 days" };
        list[8] = list[8] with { Serial = list[9].Serial, Scenario = "serial conflict with device 9" };

        // Lenovo: what Windows calls the model is a number. One machine type is on a computer without an agent only, so
        // nobody knows its name.
        for (var i = 0; i < list.Count; i++)
            if (list[i].Manufacturer == "LENOVO") list[i] = list[i] with { ModelNumber = i % 2 == 0 ? "21HD0043MZ" : "21HD005UMZ" };
        if (list.FindLastIndex(d => d is { ModelNumber: not null, HasAgent: false, InIntune: true }) is >= 0 and var nameless)
            list[nameless] = list[nameless] with { Model = "ThinkPad P15v Gen 3", ModelNumber = "21D8006XMZ" };

        // Phones (one personal), an Android tablet and an iPad
        for (var i = 0; i < 6; i++)
        {
            var (kind, label, maker, model, os, version) = i switch
            {
                3 => (FakeKind.Tablet, "Tab", "samsung", "SM-X306B", "Android", "16"),
                5 => (FakeKind.Tablet, "iPad", "Apple", "iPad (10th generation)", "iOS", "18.2"),
                _ => (FakeKind.Phone, "iPhone", "Apple", "iPhone 15", "iOS", "18.2"),
            };
            list.Add(new FakeDevice
            {
                Index = list.Count, Kind = kind, Hostname = $"user{i:000}_{label}", Manufacturer = maker,
                Model = model, Serial = i == 4 ? null : "F" + Hex(10), SmbiosUuid = Guid(),
                OsName = os, OsVersion = version, User = $"user{i:000}@example.ch",
                DirectoryId = Guid(), IntuneId = Guid(), FalconAid = Hex(32).ToLowerInvariant(), SplashtopId = $"st-{Hex(8)}", AgentId = Guid(),
                InIntune = true, PersonalPhone = i == 4, InTopdesk = i != 4,
                Scenario = i == 4 ? "personal phone: out of scope" : kind == FakeKind.Tablet ? "corporate tablet" : "corporate phone",
            });
        }

        // Hypervisors (ESXi) and VMs
        var hostIdx = new List<int>();
        for (var h = 0; h < 3; h++)
        {
            hostIdx.Add(list.Count);
            list.Add(new FakeDevice
            {
                Index = list.Count, Kind = FakeKind.Hypervisor, Hostname = $"esx-{h + 1:00}", Manufacturer = "HPE", Model = "ProLiant DL380 Gen11",
                Serial = "CZ" + Hex(8), SmbiosUuid = Guid(), Macs = [(Mac("B47AF1"), "ethernet")], OsName = "VMware ESXi", OsVersion = "8.0.3",
                RamMb = 1_048_576, DiskGb = 0, Cpu = "Intel Xeon Gold 6430", OuPath = "ou=servers,dc=corp,dc=example,dc=ch",
                DirectoryId = Guid(), IntuneId = Guid(), FalconAid = Hex(32).ToLowerInvariant(), SplashtopId = $"st-{Hex(8)}", AgentId = Guid(),
                InVCenter = true, Cluster = "cl-prod", Scenario = "ESXi hypervisor",
            });
        }
        // Each source writes them in its own way, as real ones do.
        (string Name, string Version, string Vmware)[] distributions =
        [
            ("Ubuntu 24.04.1 LTS", "24.04", "Ubuntu Linux (64-bit)"), ("Ubuntu 22.04.5 LTS", "22.04", "Ubuntu Linux (64-bit)"),
            ("Red Hat Enterprise Linux 9.4 (Plow)", "9.4", "Red Hat Enterprise Linux 9 (64-bit)"), ("Debian GNU/Linux 12 (bookworm)", "12", "Debian GNU/Linux 12 (64-bit)"),
            ("SUSE Linux Enterprise Server 15 SP5", "15.5", "SUSE Linux Enterprise 15 (64-bit)"), ("Rocky Linux 9.5 (Blue Onyx)", "9.5", "Rocky Linux (64-bit)"),
        ];
        for (var v = 0; v < 18; v++)
        {
            var uuid = Guid();
            var linux = v % 3 == 0;
            (string Name, string Version, string Vmware) os = linux ? distributions[v / 3] : ("Microsoft Windows Server 2022 Standard", "10.0.20348.2966", "Microsoft Windows Server 2022 (64-bit)");
            list.Add(new FakeDevice
            {
                Index = list.Count, Kind = FakeKind.VirtualServer, Hostname = linux ? $"lx-app{v:00}" : $"srv-app{v:00}",
                Manufacturer = "VMware, Inc.", Model = "VMware20,1",
                Serial = "VMware-" + string.Join(' ', Enumerable.Range(0, 8).Select(k => uuid.Replace("-", "").Substring(k * 2, 2))) + "-" +
                         string.Join(' ', Enumerable.Range(8, 8).Select(k => uuid.Replace("-", "").Substring(k * 2, 2))),
                SmbiosUuid = uuid, VmInstanceUuid = Guid(), Macs = [(Mac("005056"), "virtual")],
                OsName = os.Name, OsVersion = os.Version, VmwareOsName = os.Vmware,
                RamMb = 16384, DiskGb = 200, Cpu = "Intel Xeon Gold 6430", Ip = $"10.10.1.{v + 10}", OuPath = "ou=servers,dc=corp,dc=example,dc=ch",
                DirectoryId = Guid(), IntuneId = Guid(), FalconAid = Hex(32).ToLowerInvariant(), SplashtopId = $"st-{Hex(8)}", AgentId = Guid(),
                InVCenter = true, InAd = !linux, InFalcon = true, HasAgent = v % 2 == 0, HostIndex = hostIdx[v % hostIdx.Count], Cluster = "cl-prod",
                InTopdesk = v != 17, Software = serverSw.Where(_ => rnd.Next(3) > 0).ToList(),
                Scenario = v == 17 ? "unknown VM: not in TOPdesk" : "virtual server",
            });
        }

        // One bare metal server without hypervisor
        list.Add(new FakeDevice
        {
            Index = list.Count, Kind = FakeKind.BareMetalServer, Hostname = "srv-backup01", Manufacturer = "Dell Inc.", Model = "PowerEdge R760",
            Serial = Hex(7), SmbiosUuid = Guid(), Macs = [(Mac("F8BC12"), "ethernet")], OsName = "Microsoft Windows Server 2022 Standard",
            OsVersion = "10.0.20348.2966", RamMb = 262144, DiskGb = 40000, Cpu = "Intel Xeon Silver 4410Y", OuPath = "ou=servers,dc=corp,dc=example,dc=ch",
            DirectoryId = Guid(), IntuneId = Guid(), FalconAid = Hex(32).ToLowerInvariant(), SplashtopId = $"st-{Hex(8)}", AgentId = Guid(),
            InAd = true, InFalcon = true, HasAgent = true, Scenario = "bare metal server",
        });

        // Virtual machines in Azure. The last one is not in TOPdesk, the one before is switched off.
        for (var a = 0; a < azureVms; a++)
        {
            var linux = a % 2 == 1;
            var last = a == azureVms - 1;
            list.Add(new FakeDevice
            {
                Index = list.Count, Kind = FakeKind.VirtualServer, Hostname = linux ? $"az-lx{a + 1:00}" : $"az-srv{a + 1:00}",
                Manufacturer = "Microsoft Corporation", Model = "Virtual Machine",
                Serial = string.Join('-', Enumerable.Range(0, 6).Select(_ => rnd.Next(1000, 9999))) + $"-{rnd.Next(10, 99)}",
                SmbiosUuid = Guid(), Macs = [(Mac("000D3A"), "virtual")],
                OsName = linux ? "Ubuntu Linux" : "Microsoft Windows Server 2022 Datacenter Azure Edition", OsVersion = linux ? "24.04" : "10.0.20348.2966",
                RamMb = 8192, DiskGb = 128, Cpu = "Intel Xeon Platinum 8370C", Ip = $"10.60.0.{a + 4}", OuPath = "ou=servers,dc=corp,dc=example,dc=ch",
                DirectoryId = Guid(), IntuneId = Guid(), FalconAid = Hex(32).ToLowerInvariant(), SplashtopId = $"st-{Hex(8)}", AgentId = Guid(),
                AzureVmSize = linux ? "Standard_B2s" : "Standard_D2s_v5", InAd = !linux, InFalcon = !last, HasAgent = a == 0,
                InTopdesk = !last, DaysSinceSeen = a == azureVms - 2 ? 4 : 0,
                Scenario = last ? "unknown Azure VM: not in TOPdesk" : "Azure virtual machine",
            });
        }

        // An appliance vCenter knows only by the name of its virtual machine.
        list.Add(new FakeDevice
        {
            Index = list.Count, Kind = FakeKind.VirtualServer, Hostname = "Appliance (old)", NoVmwareTools = true, Manufacturer = "VMware, Inc.", Model = "VMware7,1",
            Serial = "VMware-42 2a 3b 4c 5d 6e 7f 80-91 a2 b3 c4 d5 e6 f7 08", SmbiosUuid = "422a3b4c-5d6e-7f80-91a2-b3c4d5e6f708", VmInstanceUuid = "502a3b4c-5d6e-7f80-91a2-b3c4d5e6f708",
            OsName = "OTHER", OsVersion = "", VmwareOsName = "OTHER", RamMb = 4096, DiskGb = 40,
            DirectoryId = Guid(), IntuneId = Guid(), FalconAid = Hex(32).ToLowerInvariant(), SplashtopId = $"st-{Hex(8)}", AgentId = Guid(),
            InVCenter = true, HostIndex = hostIdx[0], Cluster = "cl-prod", InTopdesk = false, Scenario = "unknown VM without VMware Tools: no hostname",
        });

        return new FakeFleet(list, now);
    }
}
