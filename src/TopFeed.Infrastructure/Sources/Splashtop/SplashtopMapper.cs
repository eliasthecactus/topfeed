using System.Globalization;
using TopFeed.Core.Model;
using TopFeed.Core.Normalization;
using TopFeed.Infrastructure.Sources.Common;

namespace TopFeed.Infrastructure.Sources.Splashtop;

/// <summary>
/// Maps a Splashtop computer (Open API JSON object or CSV export row, both flattened to string maps). The On-Prem gateway's
/// names come from its API reference (<c>uuid</c>, <c>host_name</c>, <c>status</c>, <c>platform</c>, <c>mac_addresses</c>,
/// plus what <see cref="SplashtopInventory"/> finds); the cloud's are not verified, so several aliases are accepted.
/// </summary>
public static class SplashtopMapper
{
    private static readonly string[] IdKeys = ["client_id", "clientId", "uuid", "id", "computer_id", "Client ID", "UUID"];
    // host_name is the computer's own name; name is the one shown in Splashtop, which an admin may have changed.
    private static readonly string[] NameKeys = ["host_name", "hostname", "name", "computer_name", "computerName", "Computer Name", "Name"];
    private static readonly string[] OsKeys = ["os_name", "os", "osName", "os_version", "OS", "Operating System"];
    /// <summary>Only "Windows", "MacOS" and so on: the family, not the operating system's name.</summary>
    private static readonly string[] PlatformKeys = ["platform"];
    /// <summary>The user and the OS version change often. From an older inventory they would be wrong rather than missing.</summary>
    internal static readonly TimeSpan ChangingValuesMaxAge = TimeSpan.FromDays(30);
    private const string InventoryPrefix = "inventory:";
    /// <summary>The drives as JSON; empty when the inventory could not be read this time.</summary>
    internal const string DrivesKey = "drives:";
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
        // The gateway gives no date for a computer that is offline, but it was there when it sent its inventory.
        var reported = Json.ParseDate(row.GetValueOrDefault(InventoryPrefix));
        var lastSeen = online == true ? now : new[] { lastOnline, reported }.Max() is { } at ? at < now ? at : now : (DateTimeOffset?)null;
        var serial = Get(row, SerialKeys);
        var manufacturer = Get(row, ["manufacturer"]);
        var fields = new FieldBag(lastSeen)
            .Set(FieldKeys.Hostname, hostname)
            .Set(FieldKeys.OsName, Get(row, OsKeys))
            .Set(FieldKeys.OsFamily, Get(row, PlatformKeys) is { } p && OsNormalizer.Family(p) is not (OsFamily.Unknown or OsFamily.Other) and var family ? family.ToString() : null)
            .Set(FieldKeys.Serial, serial)
            .Set(FieldKeys.Manufacturer, manufacturer)
            .Set(FieldKeys.Model, Get(row, ["model"]))
            .Build().ToDictionary(StringComparer.Ordinal);
        foreach (var (key, value) in Inventory(row, now)) fields[key] = value;
        var ips = Get(row, ["private_ip_addresses"])?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        // The gateway lists the MACs without their adapter type, so they are stored but do not count as a physical adapter.
        // Nor does it say which adapter has which address: only with a single adapter that is clear.
        var macs = Get(row, ["mac_addresses"])?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
        var adapters = macs.Select(mac => new NetworkAdapter(mac, Description: "Splashtop, unclassified", IpAddresses: macs.Length == 1 ? ips : null)).ToList();
        if (macs.Length != 1 && ips is { Length: > 0 })
            fields[FieldKeys.PrivateIpAddresses] = FieldValue.Of(string.Join(", ", ips.Distinct().Order(StringComparer.Ordinal)), lastSeen);
        return new SourceRecord
        {
            Source = SourceKind.Splashtop,
            IntegrationId = integrationId,
            RecordId = id,
            LastSeen = lastSeen,
            Ids = new Identifiers { SplashtopId = id, Hostname = hostname, Serial = serial, Manufacturer = manufacturer },
            Adapters = adapters,
            Drives = row.GetValueOrDefault(DrivesKey) is { Length: > 0 } drives ? System.Text.Json.JsonSerializer.Deserialize<List<Drive>>(drives) : null,
            UnreadFields = row.GetValueOrDefault(DrivesKey) == "" ? [SourceRecord.UnreadDrives] : [],
            Fields = fields,
        };
    }

    /// <summary>Adds the inventory to the row of the computer, under names a cloud or CSV row cannot have.</summary>
    internal static void PutInventory(Dictionary<string, string?> row, SplashtopHardware hw)
    {
        void Put(string key, object? value)
        {
            if (value is not null) row[InventoryPrefix + key] = Convert.ToString(value, CultureInfo.InvariantCulture);
        }
        if (hw.Serial is not null) row["serial_number"] = hw.Serial;
        if (hw.Manufacturer is not null) row["manufacturer"] = hw.Manufacturer;
        Put(FieldKeys.Serial, hw.Serial);
        Put(FieldKeys.Manufacturer, hw.Manufacturer);
        Put(FieldKeys.Model, hw.Model);
        Put(FieldKeys.OsName, hw.OsName);
        Put(FieldKeys.OsVersion, hw.OsVersion);
        Put(FieldKeys.OsBuild, hw.OsBuild);
        Put(FieldKeys.Domain, hw.Domain);
        Put(FieldKeys.LastLoggedOnUser, hw.LastUser);
        Put(FieldKeys.Cpu, hw.Cpu);
        Put(FieldKeys.CpuCores, hw.CpuCores);
        Put(FieldKeys.RamMb, hw.RamMb);
        Put(FieldKeys.DiskTotalGb, hw.DiskGb);
        if (hw.Drives is not null) row[DrivesKey] = System.Text.Json.JsonSerializer.Serialize(hw.Drives);
        Put("", hw.ReportedAt?.ToString("O", CultureInfo.InvariantCulture));
    }

    /// <summary>The values of the inventory with the date the computer reported them, not the date it was last online.</summary>
    private static IEnumerable<KeyValuePair<string, FieldValue>> Inventory(IReadOnlyDictionary<string, string?> row, DateTimeOffset now)
    {
        var at = Json.ParseDate(row.GetValueOrDefault(InventoryPrefix));
        var recent = at is { } t && now - t <= ChangingValuesMaxAge;
        return row.Where(kv => kv.Key.Length > InventoryPrefix.Length && kv.Key.StartsWith(InventoryPrefix, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(kv.Value))
            .Select(kv => KeyValuePair.Create(kv.Key[InventoryPrefix.Length..], FieldValue.Of(kv.Value!.Trim(), at)))
            .Where(f => recent || f.Key is not (FieldKeys.LastLoggedOnUser or FieldKeys.OsVersion or FieldKeys.OsBuild));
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
