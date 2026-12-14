using TopFeed.Core.Model;
using TopFeed.Infrastructure.Sources.Common;

namespace TopFeed.Infrastructure.Sources.Splashtop;

/// <summary>
/// Maps a Splashtop computer (Open API JSON object or CSV export row, both flattened to string maps). The On-Prem gateway's
/// names come from its API reference (<c>uuid</c>, <c>host_name</c>, <c>status</c>, <c>platform</c>, <c>mac_addresses</c>,
/// and from the inventory <c>serial_number</c>, <c>manufacturer</c>, <c>model</c>, <c>os_name</c>); the cloud's are not
/// verified, so several aliases are accepted.
/// </summary>
public static class SplashtopMapper
{
    private static readonly string[] IdKeys = ["client_id", "clientId", "uuid", "id", "computer_id", "Client ID", "UUID"];
    // host_name is the computer's own name; name is the one shown in Splashtop, which an admin may have changed.
    private static readonly string[] NameKeys = ["host_name", "hostname", "name", "computer_name", "computerName", "Computer Name", "Name"];
    private static readonly string[] OsKeys = ["os_name", "os", "osName", "os_version", "OS", "Operating System", "platform"];
    private static readonly string[] SerialKeys = ["serial_number", "serial", "Serial Number"];
    private static readonly string[] OnlineKeys = ["online", "is_online", "isOnline", "status", "Status", "Online"];
    private static readonly string[] LastOnlineKeys = ["last_online", "last_online_time", "lastOnline", "last_seen", "last_connected", "Last Online", "Last Online Time"];

    public static SourceRecord? Map(string integrationId, IReadOnlyDictionary<string, string?> row, DateTimeOffset now)
    {
        var id = Get(row, IdKeys);
        if (id is null) return null;
        var hostname = Get(row, NameKeys);
        var online = Online(Get(row, OnlineKeys));
        var lastOnline = Json.ParseDate(Get(row, LastOnlineKeys));
        var lastSeen = online == true ? now : lastOnline;
        var serial = Get(row, SerialKeys);
        var manufacturer = Get(row, ["manufacturer"]);
        var fields = new FieldBag(lastSeen)
            .Set(FieldKeys.Hostname, hostname)
            .Set(FieldKeys.OsName, Get(row, OsKeys))
            .Set(FieldKeys.OsBuild, Get(row, ["os_build"]))
            .Set(FieldKeys.Serial, serial)
            .Set(FieldKeys.Manufacturer, manufacturer)
            .Set(FieldKeys.Model, Get(row, ["model"]))
            .Set("online", online);
        var ips = Get(row, ["private_ip_addresses"])?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        // The gateway lists the MACs without their adapter type, so they are stored but do not count as a physical adapter.
        var adapters = (Get(row, ["mac_addresses"])?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [])
            .Select(mac => new NetworkAdapter(mac, Description: "Splashtop, unclassified", IpAddresses: ips)).ToList();
        return new SourceRecord
        {
            Source = SourceKind.Splashtop,
            IntegrationId = integrationId,
            RecordId = id,
            LastSeen = lastSeen,
            Ids = new Identifiers { SplashtopId = id, Hostname = hostname, Serial = serial, Manufacturer = manufacturer },
            Adapters = adapters,
            Fields = fields.Build(),
        };
    }

    private static string? Get(IReadOnlyDictionary<string, string?> row, string[] keys)
    {
        foreach (var k in keys)
        {
            if (row.TryGetValue(k, out var v) && !string.IsNullOrWhiteSpace(v)) return v.Trim();
        }
        return null;
    }

    private static bool? Online(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        null => null,
        "true" or "1" or "online" or "connected" or "yes" => true,
        "false" or "0" or "offline" or "no" => false,
        _ => null,
    };
}
