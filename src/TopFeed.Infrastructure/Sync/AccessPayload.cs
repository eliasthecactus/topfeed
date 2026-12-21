using System.Globalization;
using System.Text.Json;
using TopFeed.Core.Model;

namespace TopFeed.Infrastructure.Sync;

/// <summary>
/// Reads the "access" part of an agent payload (agent 1.8 and later) into an <see cref="AccessReport"/>. Read by hand and
/// leniently: a value of the wrong kind is read as unknown and an entry without a name is left out, so what one device
/// writes oddly never costs its inventory. Lists are cut at their limits (<see cref="AccessReport.Clean"/>).
/// </summary>
public static class AccessPayload
{
    /// <summary>Null when the payload has no access part (the device or TopFeed does not collect it, agents before 1.8).</summary>
    public static AccessReport? Read(JsonElement? access)
    {
        if (access is not { ValueKind: JsonValueKind.Object } a) return null;
        var r = Obj(a, "remote");
        var report = new AccessReport(
            Items(a, "accounts").Select(x => new LocalAccount(Str(x, "name")!, Str(x, "full_name"), Bool(x, "enabled"), Bool(x, "admin") == true,
                Time(x, "last_logon"), Time(x, "password_last_set"), Bool(x, "password_never_expires"), Str(x, "id"))).ToList(),
            Items(a, "groups").Select(x => new LocalGroup(Str(x, "name")!, Bool(x, "admin") == true, Strings(x, "members"))).ToList(),
            Items(a, "profiles").Select(x => new UserProfile(Str(x, "user")!, Str(x, "path"), Time(x, "last_used"), Bool(x, "loaded"))).ToList(),
            Items(a, "ssh_keys").Select(x => new SshKey(Str(x, "user")!, Str(x, "file"), Str(x, "type")!, Int(x, "bits"), Str(x, "fingerprint")!,
                Str(x, "comment"), Str(x, "options"))).ToList(),
            r is not { } rem ? new RemoteAccess() : new RemoteAccess(
                Bool(rem, "rdp"), Bool(rem, "rdp_nla"), Port(rem, "rdp_port"),
                Bool(rem, "ssh_server"), Bool(rem, "ssh_running"), Bool(rem, "ssh_password_login"), RootLogin(Str(rem, "ssh_root_login")), Port(rem, "ssh_port"),
                Bool(rem, "winrm"), Bool(rem, "firewall_enabled"), Strings(rem, "firewall_profiles_off") is { Count: > 0 } off ? off : null,
                Bool(rem, "screen_sharing"), Bool(rem, "remote_management")),
            Bool(a, "complete") != false,
            Strings(a, "unread"));
        return AccessReport.Clean(report);
    }

    private static readonly string[] RootLogins = ["yes", "no", "prohibit-password", "without-password", "forced-commands-only"];

    /// <summary>One of the values sshd knows ("without-password" is the old name of "prohibit-password"), else unknown.</summary>
    private static string? RootLogin(string? v) => v?.Trim().ToLowerInvariant() switch
    {
        "without-password" => "prohibit-password",
        { } s when RootLogins.Contains(s) => s,
        _ => null,
    };

    private static JsonElement? Obj(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object ? v : null;

    /// <summary>The objects of a list; anything else in it is skipped. Reads one more than the limit, so cutting it is noticed.</summary>
    private static IEnumerable<JsonElement> Items(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object).Take(AccessReport.MaxItems * AccessReport.MaxKeysPerUser + 1)
            : [];

    private static List<string> Strings(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).Take(AccessReport.MaxItems + 1).ToList()
            : [];

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) ? v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            _ => null,
        } : null;

    private static bool? Bool(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) ? v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number when v.TryGetInt32(out var n) && n is 0 or 1 => n == 1,
            JsonValueKind.String => v.GetString()?.Trim().ToLowerInvariant() switch { "true" or "1" or "yes" => true, "false" or "0" or "no" => false, _ => null },
            _ => null,
        } : null;

    private static int? Int(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && (v.ValueKind == JsonValueKind.Number ? v.TryGetInt32(out var n) : int.TryParse(v.ValueKind == JsonValueKind.String ? v.GetString() : null, NumberStyles.None, CultureInfo.InvariantCulture, out n))
            && n is >= 0 and <= 65536 ? n : null;

    private static int? Port(JsonElement e, string name) => Int(e, name) is { } p and >= 1 and <= 65535 ? p : null;

    /// <summary>A time the agent wrote as ISO 8601. Before 1980 or more than a day ahead is read as unknown (Windows writes 1601 for "never").</summary>
    private static DateTimeOffset? Time(JsonElement e, string name) =>
        Str(e, name) is { } s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t)
            && t.Year >= 1980 && t <= DateTimeOffset.UtcNow.AddDays(1) ? t.ToUniversalTime() : null;
}
