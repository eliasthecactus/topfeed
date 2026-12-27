using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using TopFeed.Core.Model;
using TopFeed.Core.Normalization;
using TopFeed.Infrastructure.Sources.Common;

namespace TopFeed.Infrastructure.Sources.TenableOt;

/// <summary>Maps assets of the Tenable OT Security GraphQL API.</summary>
public static class TenableOtMapper
{
    /// <summary>Parts of a controller's rack that Tenable lists as assets of their own.</summary>
    public static bool IsModule(string? type) => type is "BackplaneModule" or "PowerSupply" or "Io" or "Cp";

    public static SourceRecord? Map(string integrationId, JsonElement a)
    {
        if (a.Str("id") is not { } id) return null;
        var lastSeen = a.Date("lastSeen");
        // An asset without a name of its own is listed under its address, which is no name.
        var name = a.Str("name") is { } n && !IPAddress.TryParse(n, out _) ? n : null;
        var vendor = a.Str("vendor");
        var serial = a.Str("serial");
        var assetType = a.Str("type") is { } t && t != "Unknown" ? t : null;
        var deviceType = DeviceTypeOf(assetType, a.Str("category"));

        var adapters = Nodes(a, "networkInterfaces").Where(i => i.Str("mac") is not null)
            .Select(i => new NetworkAdapter(i.Str("mac")!, IpAddresses: Sorted(Nodes(i, "ips").Select(x => x.Str("ip"))) is { Count: > 0 } ips ? ips : null))
            .DistinctBy(x => MacAddressNormalizer.Normalize(x.Mac) ?? x.Mac).OrderBy(x => x.Mac, StringComparer.Ordinal).ToList();
        // The freshest IP address wins in the merge, and a sensor hears a device all day. For a computer that has an
        // agent the address would change between the two views, so there it is only listed with the network adapter.
        var ip = deviceType is "ot" or "network" or "iot" or null
            ? Sorted(Nodes(a, "ips").Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() : null)).FirstOrDefault() : null;

        return new SourceRecord
        {
            Source = SourceKind.TenableOt,
            IntegrationId = integrationId,
            RecordId = id,
            LastSeen = lastSeen,
            Ids = new Identifiers { Serial = serial, Manufacturer = vendor, Hostname = name },
            Fields = new FieldBag(lastSeen)
                .Set(FieldKeys.Hostname, name)
                .Set(FieldKeys.Serial, serial)
                .Set(FieldKeys.Manufacturer, vendor)
                .Set(FieldKeys.Model, a.Str("model") ?? a.Str("family"))
                .Set(FieldKeys.OsName, Os(a.Str("os"), vendor, deviceType))
                .Set(FieldKeys.FirmwareVersion, a.Str("firmwareVersion"))
                .Set(FieldKeys.IpAddress, ip)
                .Set(FieldKeys.DeviceType, deviceType)
                .Set(FieldKeys.IsVirtual, assetType is "VirtualServer" or "VirtualWorkstation" ? true : null)
                .Set(FieldKeys.OtAssetType, assetType)
                .Set(FieldKeys.PurdueLevel, a.Str("purdueLevel") is { Length: 6 } p && p.StartsWith("Level", StringComparison.Ordinal) ? p[5..] : null)
                .Set(FieldKeys.Criticality, a.Str("criticality") is { } c && c.EndsWith("Criticality", StringComparison.Ordinal) && c != "NoneCriticality" ? c[..^11].ToLowerInvariant() : null)
                .Set(FieldKeys.RiskScore, Risk(a.Prop("risk")))
                .Set(FieldKeys.Location, a.Str("location"))
                .SetText(FieldKeys.Description, a.Str("description"))
                .Build(),
            Adapters = adapters,
        };
    }

    /// <summary>The kind of device: ot, network, iot, computer, server, phone or tablet. Types a later version adds go by their category.</summary>
    public static string? DeviceTypeOf(string? type, string? category) => type switch
    {
        "NetworkDevice" or "Radio" or "Repeater" or "Converter" or "Firewall" or "AccessPoint" or "Hub" or "Gateway" or "SerialEthernetBridge" or "Switch"
            or "Router" or "IndustrialNetworkDevice" or "IndustrialGateway" or "IndustrialSwitch" or "IndustrialRouter" or "SecurityAppliance" => "network",
        "Workstation" or "VirtualWorkstation" or "OtWorkstation" or "Eng" => "computer",
        "Server" or "FileServer" or "WebServer" or "VirtualServer" or "DomainController" or "OtServer" or "Historian" or "HeadEndSystem"
            or "VideoManagementSystem" or "TenableIcp" or "TenableEm" or "TenableSensor" => "server",
        "Mobile" => "phone",
        "Tablet" => "tablet",
        "Iot" or "IndustrialPrinter" or "Projector" or "Panel" or "StorageDevice" or "VoipDevice" or "MedicalDevice" or "SmartTv" or "SmartHub" or "LightingControl"
            or "HvacModule" or "AccessControlSystem" or "BarcodeScanner" or "SmartSensor" or "ThreeDPrinter" or "Printer" or "Ups" or "Camera" => "iot",
        "OtDevice" or "FieldDevice" or "Actuator" or "Drive" or "IndustrialSensor" or "Inverter" or "Relay" or "RemoteIo" or "PowerMeter" or "SmartMeter"
            or "DataLogger" or "Hmi" or "Controller" or "BackplaneModule" or "PowerSupply" or "Io" or "Cp" or "Cnc" or "Robot" or "Bms" or "Rtu" or "Ied" or "Dcs" or "Plc" => "ot",
        _ => category switch { "ControllersCategory" => "ot", "IotCategory" => "iot", _ => null },
    };

    /// <summary>
    /// The risk score as a whole number: the console calculates with decimals, and a change behind the point is not worth
    /// a write to TOPdesk. An asset without a score has -1.
    /// </summary>
    private static string? Risk(JsonElement? risk) =>
        risk?.Prop("totalRisk") is { ValueKind: JsonValueKind.Number } total && total.TryGetDouble(out var score) && score >= 0
            ? Math.Round(score, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture) : null;

    /// <summary>"IOS 15.2" on a switch is Cisco's, not Apple's.</summary>
    private static string? Os(string? os, string? vendor, string? deviceType) =>
        deviceType is "network" or "ot" or "iot" && OsNormalizer.Family(os) == OsFamily.Ios
            ? ManufacturerNormalizer.Normalize(vendor) == "CISCO" ? "Cisco " + os : null
            : os;

    private static IEnumerable<JsonElement> Nodes(JsonElement e, string connection) => e.Prop(connection)?.Array("nodes") ?? [];

    /// <summary>In a fixed order, IPv4 first: the API promises none, and the first address must not change from run to run.</summary>
    private static List<string> Sorted(IEnumerable<string?> addresses) => addresses
        .Select(s => IPAddress.TryParse(s, out var ip) ? ip : null).OfType<IPAddress>()
        .Where(ip => !IPAddress.IsLoopback(ip) && !ip.IsIPv6LinkLocal)
        .OrderBy(ip => ip.AddressFamily == AddressFamily.InterNetwork ? 0 : 1).ThenBy(ip => Convert.ToHexString(ip.GetAddressBytes()), StringComparer.Ordinal)
        .Select(ip => ip.ToString()).Distinct().ToList();
}
