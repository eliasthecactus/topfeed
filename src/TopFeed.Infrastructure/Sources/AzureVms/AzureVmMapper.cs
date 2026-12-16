using System.Text.Json;
using TopFeed.Core.Model;
using TopFeed.Core.Normalization;
using TopFeed.Core.Transformation;
using TopFeed.Infrastructure.Sources.Common;

namespace TopFeed.Infrastructure.Sources.AzureVms;

/// <summary>Maps rows of the Resource Graph queries below to <see cref="SourceRecord"/>s.</summary>
public static class AzureVmMapper
{
    /// <summary>
    /// Virtual machines. <c>extended.instanceView</c> is what the VM agent and the platform report while the VM runs:
    /// it is empty for a VM that is off.
    /// </summary>
    public const string VmQuery = """
        resources
        | where type =~ 'microsoft.compute/virtualmachines'
        | project id, name, location, resourceGroup, subscriptionId, tags,
            vmId = tostring(properties.vmId),
            vmSize = tostring(properties.hardwareProfile.vmSize),
            osType = tostring(properties.storageProfile.osDisk.osType),
            imagePublisher = tostring(properties.storageProfile.imageReference.publisher),
            imageOffer = tostring(properties.storageProfile.imageReference.offer),
            configuredName = tostring(properties.osProfile.computerName),
            computerName = tostring(properties.extended.instanceView.computerName),
            osName = tostring(properties.extended.instanceView.osName),
            osVersion = tostring(properties.extended.instanceView.osVersion),
            powerState = tostring(properties.extended.instanceView.powerState.code),
            scaleSet = tostring(properties.virtualMachineScaleSet.id)
        | order by id asc
        """;

    public const string NicQuery = """
        resources
        | where type =~ 'microsoft.network/networkinterfaces' and isnotempty(properties.virtualMachine.id)
        | project id, vm = tostring(properties.virtualMachine.id), mac = tostring(properties.macAddress),
            primary = tobool(properties.primary), ipConfigurations = properties.ipConfigurations
        | order by id asc
        """;

    /// <summary>The managed disks attached to a VM. The VM itself names its disks, but not always their size.</summary>
    public const string DiskQuery = """
        resources
        | where type =~ 'microsoft.compute/disks' and isnotempty(managedBy)
        | project id, vm = tostring(managedBy), name, sizeGb = tolong(properties.diskSizeGB), sku = tostring(sku.name), osType = tostring(properties.osType)
        | order by id asc
        """;

    /// <summary>What the guest's own hardware data says, so that the records of the same VM agree.</summary>
    public const string Manufacturer = "Microsoft Corporation";
    public const string Model = "Virtual Machine";

    /// <param name="nics">The network interfaces attached to this VM.</param>
    /// <param name="disks">The disks attached to this VM; null when the disks could not be read.</param>
    public static SourceRecord? Vm(string integrationId, JsonElement vm, IReadOnlyList<JsonElement> nics, IReadOnlyList<JsonElement>? disks, string? subscriptionName, DateTimeOffset now)
    {
        var id = vm.Str("id");
        if (id is null) return null;
        // The VM ID stays when the VM moves to another resource group or subscription; the resource ID does not.
        var vmId = UuidNormalizer.Normalize(vm.Str("vmId"));

        var power = PowerState(vm.Str("powerState"));
        var lastSeen = power == "powered_on" ? now : (DateTimeOffset?)null;
        var hostname = vm.Str("computerName") ?? vm.Str("configuredName");
        var osName = OsName(vm.Str("osName"), vm.Str("osType")) ?? OsFromImage(vm);

        // Azure reports these only while the VM runs. What was read then stays; the image and the configured name stand
        // in for a VM that was never seen running.
        var unread = new List<string>();
        if (vm.Str("osName") is null) unread.AddRange([FieldKeys.OsName, FieldKeys.ServerType]);
        if (vm.Str("osVersion") is null) unread.Add(FieldKeys.OsVersion);
        if (vm.Str("computerName") is null) unread.Add(FieldKeys.Hostname);

        if (disks is null) unread.Add(SourceRecord.UnreadDrives);

        var adapters = new List<NetworkAdapter>();
        string? ip = null;
        foreach (var nic in nics.OrderByDescending(n => n.Bool("primary") == true))
        {
            var ips = nic.Array("ipConfigurations").Select(c => c.Prop("properties"))
                .OrderByDescending(p => p?.Bool("primary") == true).Select(p => p?.Str("privateIPAddress"))
                .OfType<string>().Distinct().ToList();
            ip ??= ips.FirstOrDefault(a => !a.Contains('/')); // an address block (CIDR) is no address
            if (nic.Str("mac") is { } mac)
                adapters.Add(new NetworkAdapter(mac, AdapterType.Virtual, BusType.Virtual, IsPhysical: false, Description: "Azure network interface",
                    IpAddresses: ips.Count == 0 ? null : ips));
        }

        var fields = new FieldBag(lastSeen)
            .Set(FieldKeys.Hostname, hostname)
            .Set(FieldKeys.OsName, osName)
            .Set(FieldKeys.OsVersion, vm.Str("osVersion"))
            .Set(FieldKeys.OsFamily, vm.Str("osType") is { } t ? OsNormalizer.Family(t).ToString() : null)
            .Set(FieldKeys.Manufacturer, Manufacturer)
            .Set(FieldKeys.Model, Model)
            .Set(FieldKeys.IsVirtual, true)
            // Not for Windows 10 and 11 (Azure Virtual Desktop): those are computers.
            .Set(FieldKeys.ServerType, OsNormalizer.IsServerOs(osName) || OsNormalizer.Family(osName) == OsFamily.Linux ? "virtual" : null)
            .Set(FieldKeys.PowerState, power)
            .Set(FieldKeys.IpAddress, ip)
            .Set(FieldKeys.VmName, vm.Str("name"))
            .Set(FieldKeys.AzureVmSize, vm.Str("vmSize"))
            .Set(FieldKeys.AzureRegion, vm.Str("location"))
            .Set(FieldKeys.AzureResourceGroup, ResourceGroup(id) ?? vm.Str("resourceGroup"))
            .Set(FieldKeys.AzureSubscription, subscriptionName ?? vm.Str("subscriptionId"))
            .Set(FieldKeys.AzureResourceId, id);
        foreach (var (key, value) in Tags(vm)) fields.SetText(key, value);

        return new SourceRecord
        {
            Source = SourceKind.Azure,
            IntegrationId = integrationId,
            RecordId = vmId ?? id.ToLowerInvariant(),
            LastSeen = lastSeen,
            Ids = new Identifiers { SmbiosUuid = vmId, Hostname = hostname, Manufacturer = Manufacturer },
            Fields = fields.Build(),
            UnreadFields = unread,
            Adapters = adapters,
            // The system disk first.
            Drives = DriveList.Clean((disks ?? []).OrderBy(d => d.Str("osType") is null).ThenBy(d => d.Str("name"), StringComparer.OrdinalIgnoreCase)
                .Select(d => new Drive(d.Str("name") ?? "", DiskKind(d.Str("sku")), "virtual", d.Long("sizeGb")))),
        };
    }

    /// <summary>The performance tier as the Azure portal names it; "Premium_LRS" also says how it is replicated.</summary>
    private static string? DiskKind(string? sku) => sku?.Split('_')[0].ToLowerInvariant() switch
    {
        null => null,
        "premiumv2" => "Premium SSD v2",
        "premium" => "Premium SSD",
        "standardssd" => "Standard SSD",
        "standard" => "Standard HDD",
        "ultrassd" => "Ultra Disk",
        _ => sku,
    };

    /// <summary>The tags as custom values (<c>custom_azure_tag_costcenter</c>), without the ones the Azure portal hides.</summary>
    private static IEnumerable<(string Key, string Value)> Tags(JsonElement vm)
    {
        if (vm.Prop("tags") is not { ValueKind: JsonValueKind.Object } tags) yield break;
        foreach (var tag in tags.EnumerateObject())
        {
            if (tag.Name.StartsWith("hidden-", StringComparison.OrdinalIgnoreCase) || tag.Value.ValueKind != JsonValueKind.String) continue;
            var key = CustomFields.KeyFrom("azure_tag_" + tag.Name);
            if (key.Length > "azure_tag".Length) yield return (CustomFields.Prefix + key, tag.Value.GetString()!);
        }
    }

    /// <summary>True when the VM has the tag <c>name</c>, or <c>name=value</c> with that value. Upper and lower case do not matter.</summary>
    public static bool HasTag(JsonElement vm, string filter)
    {
        var parts = filter.Split('=', 2, StringSplitOptions.TrimEntries);
        return vm.Prop("tags") is { ValueKind: JsonValueKind.Object } tags && tags.EnumerateObject().Any(t =>
            string.Equals(t.Name, parts[0], StringComparison.OrdinalIgnoreCase)
            && (parts.Length == 1 || string.Equals(t.Value.ToString().Trim(), parts[1], StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>The same words vCenter reports, so that one TOPdesk mapping fits both.</summary>
    private static string? PowerState(string? code)
    {
        if (code is null) return null;
        var state = code[(code.LastIndexOf('/') + 1)..].ToLowerInvariant();
        return state switch
        {
            "running" => "powered_on",
            "stopped" or "deallocated" => "powered_off",
            "hibernated" => "suspended",
            _ => state,
        };
    }

    /// <summary>The Linux agent reports the short distribution ID ("ubuntu", "redhat").</summary>
    private static string? OsName(string? reported, string? osType)
    {
        if (reported is null || !string.Equals(osType, "Linux", StringComparison.OrdinalIgnoreCase)) return reported;
        return reported.ToLowerInvariant() switch
        {
            "ubuntu" => "Ubuntu Linux",
            "debian" => "Debian Linux",
            "redhat" or "rhel" => "Red Hat Enterprise Linux",
            "centos" => "CentOS Linux",
            "suse" or "sles" => "SUSE Linux Enterprise Server",
            "rocky" => "Rocky Linux",
            "almalinux" => "AlmaLinux",
            "oracle" or "ol" => "Oracle Linux",
            "azurelinux" or "mariner" => "Azure Linux",
            _ => OsNormalizer.Family(reported) == OsFamily.Linux ? reported : reported + " Linux",
        };
    }

    private static string? OsFromImage(JsonElement vm)
    {
        var type = vm.Str("osType");
        if (!string.Equals(type, "Windows", StringComparison.OrdinalIgnoreCase)) return type;
        return vm.Str("imagePublisher") is "MicrosoftWindowsServer" or "MicrosoftSQLServer"
               || vm.Str("imageOffer")?.Contains("server", StringComparison.OrdinalIgnoreCase) == true ? "Windows Server" : "Windows";
    }

    /// <summary>From the resource ID, which keeps the case the resource group was created with.</summary>
    private static string? ResourceGroup(string id)
    {
        var parts = id.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i + 1 < parts.Length; i++)
            if (string.Equals(parts[i], "resourceGroups", StringComparison.OrdinalIgnoreCase)) return parts[i + 1];
        return null;
    }
}
