using System.Text.RegularExpressions;
using TopFeed.Core.Merging;
using TopFeed.Core.Model;
using TopFeed.Core.Normalization;

namespace TopFeed.Core.Classification;

/// <summary>
/// What a device is, as TopFeed derives it from the data of its sources: it decides the inactivity threshold and how
/// servers are handled, and template routing can test it ("Type (TopFeed) is server"). The TOPdesk template an asset
/// is in does not change it.
/// </summary>
public enum DeviceType
{
    Computer, Server, Phone, Tablet,
    /// <summary>Controllers, field devices, panels and other equipment of an industrial network.</summary>
    Ot,
    /// <summary>Switches, routers, firewalls, access points.</summary>
    Network,
    /// <summary>Printers, cameras, UPS and other connected devices.</summary>
    Iot,
}

public sealed record Classification(DeviceType Type, ServerType ServerType, ServerRole ServerRole, string Reason);

public static partial class DeviceClassifier
{
    /// <summary>Classifies from a single record (used for unknown-device template suggestions).</summary>
    public static Classification Classify(SourceRecord r) => Classify(
        r.Source,
        r.Field(FieldKeys.OsName),
        r.Field(FieldKeys.Model),
        r.Field(FieldKeys.ChassisType),
        r.Field(FieldKeys.DeviceType),
        deviceTypeFromOt: r.Source == SourceKind.TenableOt,
        ManufacturerNormalizer.Normalize(r.Ids.Manufacturer ?? r.Field(FieldKeys.Manufacturer)),
        r.Field(FieldKeys.IsVirtual),
        r.Field(FieldKeys.ServerRole),
        isVCenterVm: r.Source == SourceKind.VCenter && r.ParentRecordId is not null,
        isVCenterHost: r.Source == SourceKind.VCenter && r.ParentRecordId is null);

    /// <summary>Classifies a merged device.</summary>
    public static Classification Classify(MergedDevice d) => Classify(
        d.Fields.TryGetValue(FieldKeys.ServerRole, out var role) ? role.Source : SourceKind.PushAgent,
        d.Get(FieldKeys.OsName),
        d.Get(FieldKeys.Model),
        d.Get(FieldKeys.ChassisType),
        SeenOnNetworkOnly(d) ? d.Get(FieldKeys.DeviceType) : null,
        deviceTypeFromOt: d.Fields.TryGetValue(FieldKeys.DeviceType, out var type) && type.Source == SourceKind.TenableOt,
        ManufacturerNormalizer.Normalize(d.Get(FieldKeys.Manufacturer)),
        d.Get(FieldKeys.IsVirtual),
        d.Get(FieldKeys.ServerRole),
        isVCenterVm: d.Get(FieldKeys.HypervisorHost) is not null,
        isVCenterHost: string.Equals(d.Get(FieldKeys.ServerRole), "hypervisor", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Tenable OT Security guesses the type from network traffic. Its word counts only while no source that runs on the
    /// device or manages it reports an operating system: a computer with an agent never becomes a controller.
    /// </summary>
    private static bool SeenOnNetworkOnly(MergedDevice d) =>
        !d.Fields.TryGetValue(FieldKeys.DeviceType, out var type) || type.Source != SourceKind.TenableOt
        || !d.Fields.TryGetValue(FieldKeys.OsName, out var os) || os.Source == SourceKind.TenableOt;

    private static Classification Classify(
        SourceKind source, string? osName, string? model, string? chassis, string? deviceType, bool deviceTypeFromOt, string? manufacturer,
        string? isVirtual, string? serverRole, bool isVCenterVm, bool isVCenterHost)
    {
        var dt = deviceType?.ToLowerInvariant();
        var fam = OsNormalizer.Family(osName);
        // Before the operating system: "IOS 15.2" is a Cisco switch here, not a phone.
        if (deviceTypeFromOt && dt is "ot" or "network" or "iot")
            return new(dt switch { "ot" => DeviceType.Ot, "network" => DeviceType.Network, _ => DeviceType.Iot }, ServerType.Unknown, ServerRole.Unknown, "Tenable OT Security");
        if (dt is "phone" or "smartphone") return new(DeviceType.Phone, ServerType.Unknown, ServerRole.Unknown, "device type");
        if (dt is "tablet" or "ipad" || osName?.Contains("iPadOS", StringComparison.OrdinalIgnoreCase) == true) return new(DeviceType.Tablet, ServerType.Unknown, ServerRole.Unknown, "device type / OS");
        // Intune reports an iPad as "iOS" and every Android device as "Android", without a device type: only the model tells a tablet.
        if (fam is OsFamily.Ios or OsFamily.Android)
            return model is not null && TabletModel().IsMatch(model)
                ? new(DeviceType.Tablet, ServerType.Unknown, ServerRole.Unknown, "model")
                : new(DeviceType.Phone, ServerType.Unknown, ServerRole.Unknown, "OS");

        var virt = isVCenterVm
                   || string.Equals(isVirtual, "true", StringComparison.OrdinalIgnoreCase)
                   || ManufacturerNormalizer.IsHypervisorVendor(manufacturer)
                   || (manufacturer == "MICROSOFT" && chassis?.Contains("virtual", StringComparison.OrdinalIgnoreCase) == true);
        var hypervisor = isVCenterHost || fam == OsFamily.Esxi
                         || string.Equals(serverRole, "hypervisor", StringComparison.OrdinalIgnoreCase);

        // A VM in vCenter is a server unless it runs a Windows for workstations (a virtual desktop), as in Azure.
        var isServer = hypervisor || isVCenterVm && !OsNormalizer.IsWindowsClient(osName) || deviceTypeFromOt && dt == "server" || OsNormalizer.IsServerOs(osName)
                       || chassis?.Contains("server", StringComparison.OrdinalIgnoreCase) == true
                       || chassis?.Contains("rack", StringComparison.OrdinalIgnoreCase) == true
                       || (virt && fam == OsFamily.Linux);

        if (isServer)
        {
            return new(DeviceType.Server, virt ? ServerType.Virtual : ServerType.BareMetal,
                hypervisor ? ServerRole.Hypervisor : ServerRole.Os,
                hypervisor ? "hypervisor" : isVCenterVm ? "vCenter VM" : "server OS / chassis");
        }
        return new(DeviceType.Computer, ServerType.Unknown, ServerRole.Unknown, "client OS");
    }

    /// <summary>
    /// iPads ("iPad Air (5th generation)", "iPad13,16") and Samsung tablets, whose model numbers start with SM-X, SM-T or
    /// SM-P; Samsung's phones have other letters (SM-S, SM-A, SM-G). Other makers have no such pattern: a routing rule by model.
    /// </summary>
    [GeneratedRegex(@"\b(?:iPad|SM-[PTX][0-9]|Galaxy Tab)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TabletModel();
}
