using TopFeed.Core.Alerts;
using TopFeed.Core.Classification;
using TopFeed.Core.DryRun;
using TopFeed.Core.Matching;
using TopFeed.Core.Merging;
using TopFeed.Core.Model;
using TopFeed.Core.Reconciliation;
using TopFeed.Core.Relations;
using TopFeed.Core.Software;
using TopFeed.Infrastructure.Integrations;

namespace TopFeed.Host.Components.Shared;

/// <summary>
/// Plain-language names and help texts for enum values and identifiers shown in the admin UI.
/// The UI never shows raw enum names or internal keys; everything goes through these helpers.
/// </summary>
public static class Display
{
    // ---------- Sources and integrations ----------

    public static string Source(SourceKind s) => s switch
    {
        SourceKind.PushAgent => "Push agent",
        SourceKind.ActiveDirectory => "Active Directory",
        SourceKind.Intune => "Intune",
        SourceKind.CrowdStrike => "CrowdStrike Falcon",
        SourceKind.Splashtop => "Splashtop",
        SourceKind.VCenter => "vCenter",
        SourceKind.Azure => "Azure",
        SourceKind.SentinelOne => "SentinelOne",
        SourceKind.TenableOt => "Tenable OT Security",
        SourceKind.Lenovo => "Lenovo",
        SourceKind.Topdesk => "TOPdesk",
        _ => s.ToString(),
    };

    /// <summary>Source name from a stored string (enum name); unknown values are returned unchanged.</summary>
    public static string Source(string? s) =>
        string.IsNullOrEmpty(s) ? "-" : Enum.TryParse<SourceKind>(s, true, out var k) ? Source(k) : s;

    /// <summary>Comma-separated stored source list ("PushAgent, Intune") to display names.</summary>
    public static string Sources(string? list) =>
        string.IsNullOrWhiteSpace(list) ? "-" : string.Join(", ", list.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Source));

    public static string SourceHelp(SourceKind s) => s switch
    {
        SourceKind.PushAgent => "Script on the device itself. Most accurate hardware and software data.",
        SourceKind.ActiveDirectory => "Computer accounts in the on-premises directory. Reliable names, little hardware data.",
        SourceKind.Intune => "Managed devices in Microsoft Intune. Good hardware, user and compliance data.",
        SourceKind.CrowdStrike => "Endpoint protection sensor. Good activity and OS data.",
        SourceKind.Splashtop => "Remote access agent. Shows when a device was last online; hardware data from its inventory can be old.",
        SourceKind.VCenter => "VMware vCenter. Authoritative for virtual machines and hypervisor hosts.",
        SourceKind.Azure => "Virtual machines in Microsoft Azure: size, region, subscription and power state.",
        SourceKind.SentinelOne => "Endpoint protection agent. Good activity, hardware and OS data.",
        SourceKind.TenableOt => "Controllers, network devices and computers seen on the industrial network: vendor, model, firmware and Purdue level.",
        SourceKind.Topdesk => "The asset register itself.",
        _ => "",
    };

    /// <summary>Sources that deliver device data (TOPdesk is the target, not a source for mastering).</summary>
    public static IReadOnlyList<SourceKind> DataSources { get; } =
        [SourceKind.PushAgent, SourceKind.ActiveDirectory, SourceKind.Intune, SourceKind.CrowdStrike, SourceKind.Splashtop, SourceKind.VCenter, SourceKind.Azure, SourceKind.SentinelOne, SourceKind.TenableOt];

    public static string Integration(IntegrationType t) => t switch
    {
        IntegrationType.PushAgent => "Push agent",
        IntegrationType.ActiveDirectory => "Active Directory",
        IntegrationType.Intune => "Intune",
        IntegrationType.CrowdStrike => "CrowdStrike Falcon",
        IntegrationType.Splashtop => "Splashtop",
        IntegrationType.VCenter => "vCenter",
        IntegrationType.Azure => "Azure",
        IntegrationType.SentinelOne => "SentinelOne",
        IntegrationType.TenableOt => "Tenable OT Security",
        IntegrationType.Lenovo => "Lenovo warranty",
        IntegrationType.Topdesk => "TOPdesk",
        _ => t.ToString(),
    };

    public static string Integration(string? t) =>
        string.IsNullOrEmpty(t) ? "-" : Enum.TryParse<IntegrationType>(t, true, out var k) ? Integration(k) : t;

    public static string IntegrationHelp(IntegrationType t) => t switch
    {
        IntegrationType.PushAgent => "Devices report themselves with the push agent script. Each agent registers with its own secret; an admin approves new devices.",
        IntegrationType.ActiveDirectory => "Reads computer accounts over LDAP.",
        IntegrationType.Intune => "Reads managed devices from Microsoft Graph.",
        IntegrationType.CrowdStrike => "Reads hosts from the CrowdStrike Falcon API.",
        IntegrationType.Splashtop => "Reads computers from a Splashtop On-Prem gateway or the Splashtop cloud: whether they are still online, and from the gateway's inventory their serial numbers and hardware.",
        IntegrationType.VCenter => "Reads virtual machines and hosts from vCenter. Add one per vCenter.",
        IntegrationType.Azure => "Reads virtual machines from Microsoft Azure. Add one per tenant.",
        IntegrationType.SentinelOne => "Reads agents from the SentinelOne management console.",
        IntegrationType.TenableOt => "Reads assets of the industrial network from Tenable OT Security (formerly Tenable.ot).",
        IntegrationType.Lenovo => "Looks up the warranty of Lenovo devices by their serial number. It finds no devices of its own: it adds the warranty to those the sources report.",
        IntegrationType.Topdesk => "The asset register that TopFeed reads from and writes to.",
        _ => "",
    };

    // ---------- Fields ----------

    private static readonly Dictionary<string, string> FieldNames = new(StringComparer.OrdinalIgnoreCase)
    {
        [FieldKeys.Hostname] = "Hostname",
        [FieldKeys.Manufacturer] = "Manufacturer",
        [FieldKeys.Model] = "Model",
        [FieldKeys.ModelNumber] = "Model number",
        [FieldKeys.Serial] = "Serial number",
        [FieldKeys.ChassisType] = "Form factor",
        [FieldKeys.OsFamily] = "OS family",
        [FieldKeys.OsName] = "Operating system",
        [FieldKeys.OsVersion] = "OS version",
        [FieldKeys.OsBuild] = "OS build",
        [FieldKeys.OsRelease] = "OS release",
        [FieldKeys.Cpu] = "Processor",
        [FieldKeys.CpuCores] = "CPU cores",
        [FieldKeys.RamMb] = "Memory (MB)",
        [FieldKeys.DiskTotalGb] = "Disk size (GB)",
        [FieldKeys.SystemDriveUsed] = "System drive used (%)",
        [FieldKeys.Domain] = "Domain",
        [FieldKeys.OuPath] = "Directory OU",
        [FieldKeys.Description] = "Description",
        [FieldKeys.AllDescriptions] = "Descriptions of all sources",
        [FieldKeys.PrimaryUser] = "Primary user",
        [FieldKeys.LastLoggedOnUser] = "Last logged-on user",
        [FieldKeys.IpAddress] = "IP address",
        [FieldKeys.PrivateIpAddresses] = "IP addresses (Splashtop)",
        [FieldKeys.BitLocker] = "BitLocker",
        [FieldKeys.SecureBoot] = "Secure Boot",
        [FieldKeys.Tpm] = "TPM",
        [FieldKeys.BiosPassword] = "BIOS password",
        [FieldKeys.ComplianceState] = "Compliance state",
        [FieldKeys.IsEncrypted] = "Disk encrypted",
        [FieldKeys.IsVirtual] = "Virtual machine",
        [FieldKeys.ServerType] = "Server type",
        [FieldKeys.WarrantyStart] = "Warranty start",
        [FieldKeys.WarrantyEnd] = "Warranty end",
        [FieldKeys.WarrantyName] = "Warranty service",
        [FieldKeys.ShippedOn] = "Shipped on",
        [FieldKeys.AgentVersion] = "Agent version",
        [FieldKeys.Activity] = "Activity",
        [FieldKeys.ServerRole] = "Server role",
        [FieldKeys.PowerState] = "Power state",
        [FieldKeys.Cluster] = "Cluster",
        [FieldKeys.HypervisorHost] = "Hypervisor host",
        [FieldKeys.DeviceType] = "Device type",
        [FieldKeys.VmName] = "VM name",
        [FieldKeys.FirmwareVersion] = "Firmware version",
        [FieldKeys.Location] = "Location",
        [FieldKeys.OtAssetType] = "OT asset type",
        [FieldKeys.PurdueLevel] = "Purdue level",
        [FieldKeys.Criticality] = "Criticality",
        [FieldKeys.RiskScore] = "Risk score (Tenable OT, 100 is worst)",
        [FieldKeys.RiskLevel] = "Risk level (Intune)",
        [FieldKeys.ZeroTrustScore] = "Zero Trust score (CrowdStrike, 100 is best)",
        [FieldKeys.AzureVmSize] = "Azure VM size",
        [FieldKeys.AzureRegion] = "Azure region",
        [FieldKeys.AzureResourceGroup] = "Azure resource group",
        [FieldKeys.AzureSubscription] = "Azure subscription",
        [FieldKeys.AzureResourceId] = "Azure resource ID",
        [FieldKeys.RdpEnabled] = "Remote Desktop on",
        [FieldKeys.RdpNla] = "Remote Desktop with NLA",
        [FieldKeys.RdpPort] = "Remote Desktop port",
        [FieldKeys.SshServer] = "SSH server on",
        [FieldKeys.SshPasswordLogin] = "SSH accepts passwords",
        [FieldKeys.SshRootLogin] = "SSH root login",
        [FieldKeys.SshPort] = "SSH port",
        [FieldKeys.WinrmEnabled] = "WinRM on",
        [FieldKeys.FirewallEnabled] = "Firewall on",
        [FieldKeys.ScreenSharing] = "Screen Sharing on",
        [FieldKeys.RemoteManagement] = "Remote Management on",
        [FieldKeys.LocalAccounts] = "Local accounts that can log on",
        [FieldKeys.LocalAdmins] = "Local administrators",
        [FieldKeys.SshKeys] = "SSH keys",
    };

    /// <summary>All well-known field keys, sorted by display name.</summary>
    public static IReadOnlyList<string> AllFieldKeys { get; } = typeof(FieldKeys)
        .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
        .Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()!)
        .OrderBy(k => Field(k), StringComparer.OrdinalIgnoreCase).ToList();

    private sealed record CustomFieldCache(IReadOnlyDictionary<string, string> Names, IReadOnlyList<string> Keys);
    private static volatile CustomFieldCache _custom = new(new Dictionary<string, string>(), []);

    /// <summary>Called at start and whenever the Fields page is saved.</summary>
    public static void SetCustomFields(IEnumerable<TopFeed.Core.Transformation.CustomField> fields)
    {
        // Stored settings can list a key twice (edited by hand or saved by an older version): the first entry wins
        // instead of failing the start. Readers always see one complete snapshot, also while this runs.
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var f in fields)
        {
            if (f is null || string.IsNullOrWhiteSpace(f.Key)) continue;
            names.TryAdd(f.FieldKey, string.IsNullOrWhiteSpace(f.Name) ? f.Key : f.Name);
        }
        var keys = names.Keys.OrderBy(k => names[k], StringComparer.OrdinalIgnoreCase).ToList();
        _custom = new CustomFieldCache(names, keys);
    }

    /// <summary>The custom fields' keys (custom_...), sorted by name.</summary>
    public static IReadOnlyList<string> CustomFieldKeys => _custom.Keys;

    /// <summary>Built-in and custom fields, sorted by display name.</summary>
    public static IReadOnlyList<string> AllFieldKeysWithCustom =>
        AllFieldKeys.Concat(_custom.Keys).OrderBy(k => Field(k), StringComparer.OrdinalIgnoreCase).ToList();

    public static string Field(string? key)
    {
        if (string.IsNullOrEmpty(key)) return "-";
        if (FieldNames.TryGetValue(key, out var n)) return n;
        if (_custom.Names.TryGetValue(key, out var c)) return c;
        if (key.StartsWith(TopFeed.Core.Transformation.CustomFields.Prefix, StringComparison.Ordinal)) key = key[TopFeed.Core.Transformation.CustomFields.Prefix.Length..];
        var s = key.Replace('_', ' ').Trim();
        return s.Length == 0 ? "-" : char.ToUpperInvariant(s[0]) + s[1..];
    }

    // ---------- Mastering ----------

    public static string Mode(MasteringMode m) => m switch
    {
        MasteringMode.Priority => "Priority order",
        MasteringMode.Freshest => "Freshest value wins",
        _ => m.ToString(),
    };

    // ---------- Templates, classes, ownership ----------

    /// <summary>What a device is by its data (not the TOPdesk template it is in).</summary>
    public static string Type(DeviceType t) => t switch
    {
        DeviceType.Computer => "Computer",
        DeviceType.Server => "Server",
        DeviceType.Phone => "Phone",
        DeviceType.Tablet => "Tablet",
        DeviceType.Ot => "OT device",
        DeviceType.Network => "Network device",
        DeviceType.Iot => "IoT device",
        _ => t.ToString(),
    };

    public static string Type(string? t) =>
        string.IsNullOrEmpty(t) ? "-" : Enum.TryParse<DeviceType>(t, true, out var k) ? Type(k) : t;

    public static string DeviceClass(string? c) => c switch
    {
        nameof(Core.Model.DeviceClass.Physical) => "Physical",
        nameof(Core.Model.DeviceClass.Virtual) => "Virtual machine",
        nameof(Core.Model.DeviceClass.Server) => "Server",
        nameof(Core.Model.DeviceClass.VdiPersistent) => "Persistent VDI",
        nameof(Core.Model.DeviceClass.Mobile) => "Mobile",
        null or "" or nameof(Core.Model.DeviceClass.Unknown) => "Unknown",
        _ => c,
    };

    public static string ServerType(string? t) => t switch
    {
        nameof(Core.Model.ServerType.Virtual) => "Virtual",
        nameof(Core.Model.ServerType.BareMetal) => "Bare metal",
        null or "" or nameof(Core.Model.ServerType.Unknown) => "Unknown",
        _ => t,
    };

    public static string ServerRole(string? r) => r switch
    {
        nameof(Core.Model.ServerRole.Os) => "Operating system",
        nameof(Core.Model.ServerRole.Hypervisor) => "Hypervisor",
        null or "" or nameof(Core.Model.ServerRole.Unknown) => "Unknown",
        _ => r,
    };

    public static string Activity(string? a) => a switch
    {
        "active" => "Active",
        "inactive" => "Inactive",
        "orphan" => "No source",
        null or "" => "-",
        _ => Sentence(a),
    };

    public static string Ownership(FieldOwnership o) => o switch
    {
        FieldOwnership.RespectManual => "Respect manual edits",
        FieldOwnership.TopFeedOwns => "TopFeed always wins",
        _ => o.ToString(),
    };

    /// <summary>What happens to software the newest reports of a device no longer list.</summary>
    public static string MissingSoftware(DateTimeOffset since, int count) => since.AddDays(InstallStatus.GraceDays) is var end && end > DateTimeOffset.UtcNow
        ? $"The newest reports no longer list this software. It is removed from the device after {Fmt.Date(end)}, once {InstallStatus.GraceReports} reports in a row did not list it ({count} so far)."
        : $"The newest reports no longer list this software. The {InstallStatus.GraceDays} days are over: it is removed with the next report that does not list it.";

    public static string Granularity(VersionGranularity g) => g switch
    {
        VersionGranularity.Full => "Every version (1.2.3.4)",
        VersionGranularity.MajorMinor => "Major and minor (1.2)",
        VersionGranularity.Major => "Major only (1)",
        _ => g.ToString(),
    };

    public static string RelationTarget(RelationTarget t) => t switch
    {
        Core.Relations.RelationTarget.Host => "Hypervisor host",
        Core.Relations.RelationTarget.Cluster => "No link",
        _ => t.ToString(),
    };

    // ---------- Matching ----------

    public static string Outcome(string? o) => o switch
    {
        nameof(MatchOutcome.Linked) => "Linked",
        nameof(MatchOutcome.WeakLinked) => "Linked by name only",
        nameof(MatchOutcome.Conflict) => "Conflict",
        nameof(MatchOutcome.Candidate) => "Possible match",
        nameof(MatchOutcome.Unmatched) => "No match",
        nameof(MatchOutcome.OutOfScope) => "Out of scope",
        null or "" => "-",
        _ => o,
    };

    public static string Method(string? m) => m switch
    {
        nameof(MatchMethod.Existing) => "Existing link",
        nameof(MatchMethod.IdentityAnchor) => "Device ID",
        nameof(MatchMethod.Serial) => "Serial number",
        nameof(MatchMethod.Mac) => "MAC address",
        nameof(MatchMethod.HostnameScored) => "Hostname with evidence",
        nameof(MatchMethod.HostnameWeak) => "Hostname only",
        nameof(MatchMethod.NameAndMac) => "Hostname and MAC address",
        nameof(MatchMethod.Manual) => "Linked manually",
        null or "" or nameof(MatchMethod.None) => "-",
        _ => m,
    };

    // ---------- Alerts and notifications ----------

    public static string AlertType(AlertType t) => t switch
    {
        Core.Alerts.AlertType.UnknownDevice => "Unknown device",
        Core.Alerts.AlertType.MatchConflict => "Matching conflict",
        Core.Alerts.AlertType.HardwareChange => "Hardware changed",
        Core.Alerts.AlertType.HostnameUncorroborated => "Hostname match without evidence",
        Core.Alerts.AlertType.DeviceInactive => "Inactive device",
        Core.Alerts.AlertType.TopdeskOnly => "Only in TOPdesk",
        Core.Alerts.AlertType.GhostDevice => "Inactive or retired device still seen",
        Core.Alerts.AlertType.AgentGap => "Missing security agent",
        Core.Alerts.AlertType.SecurityPostureMismatch => "Security settings differ",
        Core.Alerts.AlertType.SyncFailure => "Sync failure",
        Core.Alerts.AlertType.Anomaly => "Too many alerts at once",
        Core.Alerts.AlertType.ManualChangeConflict => "Manual edit in TOPdesk",
        Core.Alerts.AlertType.AgentApprovalPending => "Push agent waiting for approval",
        Core.Alerts.AlertType.CertificateExpiry => "Certificate expires",
        Core.Alerts.AlertType.WrongTemplate => "Wrong template",
        Core.Alerts.AlertType.DuplicateSerial => "Duplicate serial number in Splashtop",
        Core.Alerts.AlertType.ValueNotWritten => "Value not written to TOPdesk",
        Core.Alerts.AlertType.AgentErrors => "Push agent reports errors",
        _ => t.ToString(),
    };

    public static string AlertType(string? t) =>
        string.IsNullOrEmpty(t) ? "-" : Enum.TryParse<AlertType>(t, true, out var k) ? AlertType(k) : t;

    public static string AlertTypeHelp(AlertType t) => t switch
    {
        Core.Alerts.AlertType.UnknownDevice => "A device reports to a source but has no asset in TOPdesk.",
        Core.Alerts.AlertType.MatchConflict => "Records point to different devices (same serial or MAC on two assets, unstable identity).",
        Core.Alerts.AlertType.HardwareChange => "A device's serial number or mainboard changed.",
        Core.Alerts.AlertType.HostnameUncorroborated => "A record matches an asset by hostname only, and nothing else confirms it.",
        Core.Alerts.AlertType.DeviceInactive => "An asset marked as in use has not been seen for longer than its inactivity threshold.",
        Core.Alerts.AlertType.TopdeskOnly => "An asset is in use in TOPdesk but no source has reported it for a long time.",
        Core.Alerts.AlertType.GhostDevice => "An asset is retired or disabled, but the device is still active somewhere.",
        Core.Alerts.AlertType.AgentGap => "A Windows device is active but has no security sensor (CrowdStrike, SentinelOne) or push agent.",
        Core.Alerts.AlertType.SecurityPostureMismatch => "Sources disagree about encryption, Secure Boot or TPM.",
        Core.Alerts.AlertType.SyncFailure => "An integration failed several times in a row or returned far fewer records.",
        Core.Alerts.AlertType.Anomaly => "One run produced unusually many alerts of one type, so they were held back.",
        Core.Alerts.AlertType.ManualChangeConflict => "Someone edited a field in TOPdesk that TopFeed also maintains.",
        Core.Alerts.AlertType.AgentApprovalPending => "A push agent registered without an enrollment key and waits for an admin to approve it.",
        Core.Alerts.AlertType.CertificateExpiry => "An uploaded server certificate or trusted CA certificate expires within 30 days or has expired.",
        Core.Alerts.AlertType.WrongTemplate => "A template routing rule on the TOPdesk mapping page says an asset belongs in another template than the one it is in.",
        Core.Alerts.AlertType.DuplicateSerial => "Splashtop lists several computers with the same serial number. TopFeed keeps using the same one.",
        Core.Alerts.AlertType.ValueNotWritten => "A value cannot be written to a TOPdesk field, mostly because the dropdown has no option for it. One alert per field and value, naming the devices.",
        Core.Alerts.AlertType.AgentErrors => "The push agent on a device logged errors (a failed update, a refused report, a broken installation) and sent them with its last report. Agent 1.8 and later.",
        _ => "",
    };

    public static string Channel(AlertChannel c) => c switch
    {
        AlertChannel.Email => "E-mail",
        AlertChannel.TopdeskIncident => "TOPdesk incident",
        AlertChannel.Both => "E-mail and TOPdesk incident",
        AlertChannel.Off => "Not sent",
        _ => c.ToString(),
    };

    public static string AlertStatus(string? s) => s switch
    {
        "open" => "Open",
        "acknowledged" => "Acknowledged",
        "suppressed" => "Suppressed",
        "resolved" => "Resolved",
        null or "" => "-",
        _ => Sentence(s),
    };

    public static string RecipientGroup(string? g) => g switch
    {
        "support" => "Support",
        "asset_manager" => "Asset managers",
        "security" => "Security",
        "admins" => "Administrators",
        null or "" => "-",
        _ => Sentence(g.Replace('_', ' ')),
    };

    // ---------- Dry run and runs ----------

    public static string WriteKind(WriteKind k) => k switch
    {
        Core.DryRun.WriteKind.TopdeskFieldUpdate => "Update asset fields in TOPdesk",
        Core.DryRun.WriteKind.TopdeskAssetCreate => "Create hardware assets (manual)",
        Core.DryRun.WriteKind.TopdeskSoftwareAssetCreate => "Create software assets",
        Core.DryRun.WriteKind.TopdeskSoftwareAssetStatus => "Change software asset status",
        Core.DryRun.WriteKind.TopdeskSoftwareAssetRemove => "Remove unused software assets",
        Core.DryRun.WriteKind.TopdeskSoftwareGrid => "Update software device lists",
        Core.DryRun.WriteKind.TopdeskSoftwareLinks => "Link software assets to devices",
        Core.DryRun.WriteKind.TopdeskRelation => "Link virtual machines to hosts",
        Core.DryRun.WriteKind.TopdeskSourcesGrid => "Update the list of sources on assets",
        Core.DryRun.WriteKind.TopdeskInstalledSoftwareGrid => "Update the list of installed software on assets",
        Core.DryRun.WriteKind.TopdeskNetworkGrid => "Update the list of network adapters on assets",
        Core.DryRun.WriteKind.TopdeskDrivesGrid => "Update the list of drives on assets",
        Core.DryRun.WriteKind.TopdeskAccountsGrid => "Update the list of local accounts on assets",
        Core.DryRun.WriteKind.TopdeskAssetStatus => "Set assets to in use or inactive",
        Core.DryRun.WriteKind.TopdeskIncident => "Create TOPdesk incidents",
        Core.DryRun.WriteKind.Email => "Send e-mails",
        _ => k.ToString(),
    };

    public static string WriteKind(string? k) =>
        string.IsNullOrEmpty(k) ? "-" : Enum.TryParse<WriteKind>(k, true, out var w) ? WriteKind(w) : k;

    public static string ActionStatus(string? s) => s switch
    {
        "Planned" => "Planned (dry run)",
        "Executed" => "Done",
        "Failed" => "Failed",
        null or "" => "-",
        _ => s,
    };

    public static string RunStatus(string? s) => s switch
    {
        "ok" => "Succeeded",
        "partial" => "Partly failed",
        "failed" => "Failed",
        "running" => "Running",
        null or "" => "-",
        _ => Sentence(s),
    };

    public static string Job(string? job) => job switch
    {
        null or "" => "-",
        "manual (UI)" => "Started manually",
        "manual (API)" or "manual" => "Started by API",
        "scheduled" or "schedule" => "Scheduled",
        _ => Sentence(job),
    };

    public static string AuditArea(string? a) => a switch
    {
        "settings" => "Settings",
        "integration" => "Integrations",
        "api_key" => "API keys",
        "alert" => "Alerts",
        "binding" => "Device links",
        "notifications" => "Notifications",
        "software" => "Software",
        "agent" => "Agent deployment",
        "trusted_ca" => "Trusted certificates",
        "server_certificate" => "Server certificate",
        "local_admin" => "Local administrator",
        "local_viewer" => "Local viewers",
        "reset" => "Reset",
        "dashboard" => "Dashboards",
        "dashboard_link" => "Dashboard links",
        null or "" => "-",
        _ => Sentence(a.Replace('_', ' ')),
    };

    public static string SettingKey(string? k) => k switch
    {
        "dry_run" => "Dry run",
        "rules" => "Rules",
        "topdesk_mapping" => "TOPdesk mapping",
        "notifications" => "Notifications",
        "syslog" => "Syslog",
        "network_access" => "Network access",
        "reporting" => "Excel and Power BI",
        "topdesk_card" => "TOPdesk card",
        "agent" => "Agent deployment",
        "data" => "Data",
        "everything" => "Everything",
        _ => k ?? "-",
    };

    public static string Health(string h) => h switch
    {
        "Healthy" => "Healthy",
        "Degraded" => "Needs attention",
        "Unhealthy" => "Failing",
        "Disabled" => "Disabled",
        _ => h,
    };

    private static string Sentence(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
}
