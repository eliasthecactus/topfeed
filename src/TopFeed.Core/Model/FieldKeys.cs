namespace TopFeed.Core.Model;

/// <summary>Well-known field keys. Adapters may add more; mapping to TOPdesk is configured per template.</summary>
public static class FieldKeys
{
    public const string Hostname = "hostname";
    public const string Manufacturer = "manufacturer";
    public const string Model = "model";
    /// <summary>
    /// Lenovo's number for the configuration, such as 21D8006XMZ, where <see cref="Model"/> has the name. Taken from the
    /// model a source reports when a device is merged (<see cref="Normalization.LenovoModels"/>).
    /// </summary>
    public const string ModelNumber = "model_number";
    public const string Serial = "serial_number";
    public const string ChassisType = "chassis_type";
    public const string OsFamily = "os_family";
    public const string OsName = "os_name";
    public const string OsVersion = "os_version";
    public const string OsBuild = "os_build";
    /// <summary>What Microsoft calls the build of a Windows 10 or 11: "24H2". Worked out when a device is merged, not reported by a source.</summary>
    public const string OsRelease = "os_release";
    public const string Cpu = "cpu";
    public const string CpuCores = "cpu_cores";
    public const string RamMb = "ram_mb";
    public const string DiskTotalGb = "disk_total_gb";
    /// <summary>
    /// How full the drive with the operating system is, in percent and in steps of <see cref="DriveList.StepPercent"/>.
    /// Worked out from the drives a source reports (<see cref="DriveList.SystemVolume"/>), not reported as such.
    /// </summary>
    public const string SystemDriveUsed = "system_drive_used";
    public const string Domain = "domain";
    public const string OuPath = "ou_path";
    /// <summary>What an administrator wrote about the device: the description in Active Directory or the notes in Intune or vCenter.</summary>
    public const string Description = "description";
    /// <summary>
    /// The descriptions of all sources in one text, each with the name of its source. Put together from
    /// <see cref="Description"/> when a device is merged (<see cref="Merging.FieldMerger"/>), not reported by a source.
    /// </summary>
    public const string AllDescriptions = "all_descriptions";
    public const string PrimaryUser = "primary_user";
    public const string LastLoggedOnUser = "last_logged_on_user";
    public const string IpAddress = "ip_address";
    /// <summary>All addresses of a computer whose source does not say which adapter has which (Splashtop).</summary>
    public const string PrivateIpAddresses = "private_ip_addresses";
    /// <summary>Names in DNS that someone entered for an address of the device (<see cref="Dns.DnsAssignment"/>), comma-separated. Found by TopFeed in the zones of Active Directory.</summary>
    public const string DnsNames = "dns_names";
    /// <summary>Names in DNS that point to another name of the device (CNAME), comma-separated.</summary>
    public const string DnsAliases = "dns_aliases";
    public const string BitLocker = "bitlocker";
    public const string SecureBoot = "secure_boot";
    public const string Tpm = "tpm";
    public const string BiosPassword = "bios_password";
    public const string ComplianceState = "compliance_state";
    public const string IsEncrypted = "is_encrypted";
    public const string IsVirtual = "is_virtual";
    public const string ServerType = "server_type";
    public const string ServerRole = "server_role";
    public const string PowerState = "power_state";
    public const string Cluster = "cluster";
    public const string HypervisorHost = "hypervisor_host";
    public const string DeviceType = "device_type";
    /// <summary>Name of the virtual machine in vCenter or Azure, which can differ from its hostname.</summary>
    public const string VmName = "vm_name";
    /// <summary>Firmware of a device without an operating system of its own, such as a controller or a switch.</summary>
    public const string FirmwareVersion = "firmware_version";
    public const string Location = "location";
    /// <summary>What Tenable OT Security takes the device for, for example Plc, Hmi or IndustrialSwitch.</summary>
    public const string OtAssetType = "ot_asset_type";
    /// <summary>Level in the Purdue model, 0 to 4.</summary>
    public const string PurdueLevel = "purdue_level";
    public const string Criticality = "criticality";
    /// <summary>Risk of the asset as Tenable OT Security scores it, 0 to 100, higher is worse.</summary>
    public const string RiskScore = "risk_score";
    /// <summary>Risk level the security partner connected to Intune reports: secured, low, medium, high or compromised.</summary>
    public const string RiskLevel = "risk_level";
    /// <summary>CrowdStrike Zero Trust Assessment, 1 to 100. The other way round than a risk score: higher is better.</summary>
    public const string ZeroTrustScore = "zero_trust_score";
    public const string AzureVmSize = "azure_vm_size";
    public const string AzureRegion = "azure_region";
    public const string AzureResourceGroup = "azure_resource_group";
    public const string AzureSubscription = "azure_subscription";
    public const string AzureResourceId = "azure_resource_id";
    // The warranty of a Lenovo device, looked up at Lenovo by its serial number (Warranty). Days as yyyy-MM-dd.
    public const string WarrantyStart = "warranty_start";
    public const string WarrantyEnd = "warranty_end";
    /// <summary>The service that ends last, as Lenovo calls it.</summary>
    public const string WarrantyName = "warranty_name";
    /// <summary>When Lenovo delivered the device.</summary>
    public const string ShippedOn = "shipped_on";
    // Accounts and access, from the push agent (1.8 and later) when the device and TopFeed allow it (AccessReport).
    public const string RdpEnabled = "rdp_enabled";
    /// <summary>Remote Desktop asks for Network Level Authentication. Only while Remote Desktop is on.</summary>
    public const string RdpNla = "rdp_nla";
    public const string RdpPort = "rdp_port";
    /// <summary>An SSH server runs or starts with the device (Windows OpenSSH, sshd, Remote Login on macOS).</summary>
    public const string SshServer = "ssh_server";
    public const string SshPasswordLogin = "ssh_password_login";
    public const string SshRootLogin = "ssh_root_login";
    public const string SshPort = "ssh_port";
    public const string WinrmEnabled = "winrm_enabled";
    public const string FirewallEnabled = "firewall_enabled";
    public const string ScreenSharing = "screen_sharing";
    public const string RemoteManagement = "remote_management";
    /// <summary>Number of local accounts that can log on.</summary>
    public const string LocalAccounts = "local_accounts";
    /// <summary>Members of the local groups that give administrator rights, comma-separated.</summary>
    public const string LocalAdmins = "local_admins";
    /// <summary>Number of public keys that may log on over SSH.</summary>
    public const string SshKeys = "ssh_keys";
    /// <summary>Version of the push agent script that sent the inventory.</summary>
    public const string AgentVersion = "agent_version";
    /// <summary>
    /// What the sources show: "Active", or "Inactive" (not seen for longer than the threshold of Rules, Inactivity,
    /// reported as disabled, or in no source any more). Set by TopFeed, not reported by a source.
    /// </summary>
    public const string Activity = "activity";
}
