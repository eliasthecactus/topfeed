using TopFeed.Core.Model;
using TopFeed.Infrastructure.Sources.Common;

namespace TopFeed.Infrastructure.Sources.Splashtop;

/// <summary>
/// Maps a Splashtop computer (Open API JSON object or CSV export row, both flattened to string maps). Field names are
/// not verified against the docs, so several aliases are accepted. Records carry hostname and OS only.
/// </summary>
public static class SplashtopMapper
{
    private static readonly string[] IdKeys = ["client_id", "clientId", "uuid", "id", "computer_id", "Client ID", "UUID"];
    private static readonly string[] NameKeys = ["name", "computer_name", "computerName", "hostname", "host_name", "Computer Name", "Name"];
    private static readonly string[] OsKeys = ["os", "os_name", "osName", "os_version", "OS", "Operating System"];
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
        var fields = new FieldBag(lastSeen)
            .Set(FieldKeys.Hostname, hostname)
            .Set(FieldKeys.OsName, Get(row, OsKeys))
            .Set("online", online);
        return new SourceRecord
        {
            Source = SourceKind.Splashtop,
            IntegrationId = integrationId,
            RecordId = id,
            LastSeen = lastSeen,
            Ids = new Identifiers { SplashtopId = id, Hostname = hostname },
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
        "true" or "1" or "online" or "yes" => true,
        "false" or "0" or "offline" or "no" => false,
        _ => null,
    };
}
