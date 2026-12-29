using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using TopFeed.Core.Model;
using TopFeed.Core.Normalization;
using TopFeed.Core.Software;
using TopFeed.Infrastructure.Sources.Common;

namespace TopFeed.Infrastructure.Sources.SentinelOne;

/// <summary>Maps agents (<c>/web/api/v2.1/agents</c>) and their applications.</summary>
public static class SentinelOneMapper
{
    public const string SiteField = "s1_site", StateField = "s1_state", AgentVersionField = "s1_agent_version";

    public static SourceRecord? Map(string integrationId, JsonElement a)
    {
        // An uninstalled agent says nothing about the device any more.
        if (a.Str("id") is not { } id || a.Bool("isUninstalled") == true) return null;
        var lastSeen = a.Date("lastActiveDate");
        var hostname = a.Str("computerName");
        var serial = a.Str("serialNumber");
        var (manufacturer, model) = Model(a.Str("modelName"));
        var family = a.Str("osType")?.ToLowerInvariant() switch
        {
            { } t when t.StartsWith("windows", StringComparison.Ordinal) => OsFamily.Windows, // also windows_legacy
            "macos" => OsFamily.MacOs,
            "linux" => OsFamily.Linux,
            _ => OsFamily.Unknown,
        };

        var nics = a.Array("networkInterfaces").ToList();
        var adapters = nics.Where(n => n.Str("physical") is not null).Select(n => new NetworkAdapter(n.Str("physical")!, Description: n.Str("name"),
            IpAddresses: Addresses(n) is { Count: > 0 } ips ? ips : null,
            Gateways: n.Str("gatewayIp") is { } g ? [g] : null)).ToList();
        // The address of the adapter with a gateway: the others belong to VPN clients, containers and the like.
        var ip = nics.OrderBy(n => n.Str("gatewayIp") is null ? 1 : 0).SelectMany(Addresses).FirstOrDefault(IsUsableIPv4);

        return new SourceRecord
        {
            Source = SourceKind.SentinelOne,
            IntegrationId = integrationId,
            RecordId = id,
            LastSeen = lastSeen,
            Ids = new Identifiers { Serial = serial, Manufacturer = manufacturer, Hostname = hostname },
            // The last user is left out on purpose: SentinelOne gives the name without its domain, the push agent with it,
            // and since the freshest value wins, TOPdesk would get the two spellings in turn.
            Fields = new FieldBag(lastSeen)
                .Set(FieldKeys.Hostname, hostname)
                .Set(FieldKeys.Serial, serial)
                .Set(FieldKeys.Manufacturer, manufacturer)
                .Set(FieldKeys.Model, model)
                .Set(FieldKeys.OsName, a.Str("osName"))
                .Set(FieldKeys.OsFamily, family == OsFamily.Unknown ? null : family.ToString())
                .Set(FieldKeys.OsBuild, family == OsFamily.Windows ? a.Str("osRevision") : null)
                .Set(FieldKeys.Domain, a.Str("domain") is { } d && !d.Equals("WORKGROUP", StringComparison.OrdinalIgnoreCase) ? d : null)
                .Set(FieldKeys.IpAddress, ip)
                .Set(FieldKeys.ChassisType, ChassisNormalizer.Normalize(a.Str("machineType")))
                .Set(FieldKeys.Cpu, a.Str("cpuId"))
                .Set(FieldKeys.CpuCores, Positive(a.Long("coreCount")))
                .Set(FieldKeys.RamMb, Positive(a.Long("totalMemory")))
                .Set(AgentVersionField, a.Str("agentVersion"))
                .Set(SiteField, a.Str("siteName"))
                .Set(StateField, a.Bool("isDecommissioned") == true ? "decommissioned" : null)
                .Build(),
            Adapters = adapters,
        };
    }

    public static SoftwareItem? MapApplication(JsonElement a) =>
        a.Str("name") is { } name ? new SoftwareItem(name, a.Str("version"), a.Str("publisher"), InstalledOn: InstallDate.Read(a.Str("installedDate"))) : null;

    /// <summary>"LENOVO - 20XW004AMZ" is manufacturer and model. Only a known vendor is split off: a wrong manufacturer blocks a match by serial number.</summary>
    private static (string? Manufacturer, string? Model) Model(string? raw)
    {
        var at = raw?.IndexOf(" - ", StringComparison.Ordinal) ?? -1;
        return at > 0 && ManufacturerNormalizer.IsKnown(raw![..at]) ? (raw[..at].Trim(), raw[(at + 3)..].Trim()) : (null, raw);
    }

    private static List<string> Addresses(JsonElement nic) => nic.Array("inet").Concat(nic.Array("inet6"))
        .Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).Where(s => s.Length > 0).ToList();

    private static bool IsUsableIPv4(string s) =>
        IPAddress.TryParse(s, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip) && !s.StartsWith("169.254.", StringComparison.Ordinal);

    private static long? Positive(long? n) => n > 0 ? n : null;
}
