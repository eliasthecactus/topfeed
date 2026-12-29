namespace TopFeed.Core.Model;

/// <summary>Kind of integration a record comes from.</summary>
public enum SourceKind
{
    PushAgent,
    ActiveDirectory,
    Intune,
    CrowdStrike,
    Splashtop,
    VCenter,
    Topdesk,
    Azure,
    SentinelOne,
    TenableOt,
    /// <summary>Lenovo's warranty data: values for devices that are known already, never a record of its own.</summary>
    Lenovo,
}

public enum Ownership { Unknown, Corporate, Personal }

public enum DeviceClass { Unknown, Physical, Virtual, Server, VdiPersistent, Mobile }

public enum ServerType { Unknown, Virtual, BareMetal }

public enum ServerRole { Unknown, Os, Hypervisor }

public enum OsFamily { Unknown, Windows, Linux, MacOs, Ios, Android, Esxi, Other }

/// <summary>Hard disable signal reported by a source (AD account disabled, Intune retired, Falcon hidden).</summary>
public sealed record DisableSignal(string Reason, DateTimeOffset? Since);

/// <summary>A value of one field as reported by one source record.</summary>
/// <param name="Value">Canonical string value (numbers invariant, structured values as compact JSON). Null = unknown.</param>
/// <param name="SourceUpdatedAt">When the source says the value was observed. Falls back to the record's LastSeen.</param>
public sealed record FieldValue(string? Value, DateTimeOffset? SourceUpdatedAt = null)
{
    public static FieldValue Of(string? value, DateTimeOffset? at = null) => new(value, at);
    public static FieldValue Of(long? value, DateTimeOffset? at = null) =>
        new(value?.ToString(System.Globalization.CultureInfo.InvariantCulture), at);
    public static FieldValue Of(bool? value, DateTimeOffset? at = null) =>
        new(value is null ? null : value.Value ? "true" : "false", at);
}

/// <summary>Kind of network adapter as classified by the reporting source.</summary>
public enum AdapterType { Unknown, Ethernet, Wifi, Cellular, Virtual, Vpn, Bluetooth, UsbDock }

public enum BusType { Unknown, Pci, Usb, Thunderbolt, Virtual }

/// <param name="Gateways">Default gateways of the adapter, when the source reports them.</param>
/// <param name="DnsServers">DNS servers the adapter uses, when the source reports them.</param>
/// <param name="Dhcp">The adapter takes its address from DHCP; null when the source does not say.</param>
/// <param name="Network">Network a virtual adapter is connected to (the port group in vCenter), when the source reports it.</param>
public sealed record NetworkAdapter(
    string Mac,
    AdapterType Type = AdapterType.Unknown,
    BusType Bus = BusType.Unknown,
    bool? IsPhysical = null,
    string? Description = null,
    IReadOnlyList<string>? IpAddresses = null,
    IReadOnlyList<string>? Gateways = null,
    IReadOnlyList<string>? DnsServers = null,
    bool? Dhcp = null,
    string? Network = null);

/// <summary>Cross-source identifiers and hardware keys of a record.</summary>
public sealed record Identifiers
{
    public string? Serial { get; init; }
    public string? Manufacturer { get; init; }
    public string? SmbiosUuid { get; init; }
    public IReadOnlyList<string> Imeis { get; init; } = [];
    public string? Hostname { get; init; }
    public string? EntraDeviceId { get; init; }
    public string? AdObjectGuid { get; init; }
    public string? IntuneDeviceId { get; init; }
    public string? FalconAid { get; init; }
    public string? SplashtopId { get; init; }
    public string? VCenterVmInstanceUuid { get; init; }
    public string? AgentId { get; init; }
}

public enum SoftwareScope { Machine, User }

/// <param name="InstalledOn">When it was installed or last updated, as far as the source says so (<see cref="Software.InstallDate"/>).</param>
public sealed record SoftwareItem(
    string Name,
    string? Version,
    string? Publisher = null,
    SoftwareScope Scope = SoftwareScope.Machine,
    string? UpgradeCode = null,
    string? PackageFamilyName = null,
    string? Architecture = null,
    DateOnly? InstalledOn = null);

/// <summary>Full software state of one record. <see cref="IsComplete"/> must be true for an empty list to count.</summary>
public sealed record SoftwareReport(IReadOnlyList<SoftwareItem> Items, bool IsComplete, bool AllUserProfilesEnumerated = true);

/// <summary>
/// Canonical, normalized representation of one record of one source. Every adapter produces these.
/// </summary>
public sealed record SourceRecord
{
    public required SourceKind Source { get; init; }

    /// <summary>Integration instance (e.g. two vCenters). Defaults to the source kind.</summary>
    public string IntegrationId { get; init; } = "";

    /// <summary>Stable ID of the record inside its source (objectGUID, AID, managedDevice.id, instance UUID, ...).</summary>
    public required string RecordId { get; init; }

    /// <summary>Agent snapshot time, used to reject late reports even when activity is unchanged.</summary>
    public DateTimeOffset? CollectedAt { get; init; }
    /// <summary>Source-reported last activity.</summary>
    public DateTimeOffset? LastSeen { get; init; }

    public Identifiers Ids { get; init; } = new();
    public IReadOnlyDictionary<string, FieldValue> Fields { get; init; } = new Dictionary<string, FieldValue>();
    /// <summary>
    /// Fields the source could not read this time although it normally does. The stored value stays, so a failed request
    /// does not look like an emptied value. A value in <see cref="Fields"/> then only counts when none is stored yet.
    /// Not stored.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyCollection<string> UnreadFields { get; init; } = [];
    public IReadOnlyList<NetworkAdapter> Adapters { get; init; } = [];
    /// <summary>The built-in drives; null when the source does not report any.</summary>
    public IReadOnlyList<Drive>? Drives { get; init; }
    /// <summary>In <see cref="UnreadFields"/>: the drives as a whole, or only which volumes are on them.</summary>
    public const string UnreadDrives = "drives", UnreadDriveVolumes = "drive_volumes";
    /// <summary>In <see cref="UnreadFields"/>: the addresses, gateways, DNS servers and DHCP of the network adapters.</summary>
    public const string UnreadAdapterDetails = "adapter_details";
    public SoftwareReport? Software { get; init; }
    /// <summary>Accounts and access of the device (push agent 1.8 and later); null when not collected.</summary>
    public AccessReport? Access { get; init; }
    public DisableSignal? Disabled { get; init; }
    public Ownership Ownership { get; init; } = Ownership.Unknown;

    /// <summary>For VMs: record ID of the hypervisor host record in the same source (vCenter host MoRef).</summary>
    public string? ParentRecordId { get; init; }

    public string? Field(string key) => Fields.TryGetValue(key, out var v) ? v.Value : null;
}
