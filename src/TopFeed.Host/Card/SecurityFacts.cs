using System.Text.Json;
using TopFeed.Core.Alerts;
using TopFeed.Core.Model;

namespace TopFeed.Host.Card;

/// <summary>
/// Drive encryption, TPM, Secure Boot and compliance in words. The agent sends the first two as objects, which are kept as
/// JSON; what cannot be read is left out, never shown as "off".
/// </summary>
public static class SecurityFacts
{
    /// <summary>Label and value, only what a source reports.</summary>
    /// <param name="value">The merged value of a field, null when there is none.</param>
    /// <param name="drives">The drives the card shows.</param>
    public static List<(string Label, string Value)> Of(Func<string, string?> value, IReadOnlyList<Drive> drives)
    {
        var facts = new List<(string, string)>();
        void Add(string label, string? text) { if (!string.IsNullOrWhiteSpace(text)) facts.Add((label, text)); }

        var system = DriveList.SystemVolume(drives);
        var others = drives.SelectMany(d => d.Volumes ?? []).Where(v => v.Encrypted == false && !ReferenceEquals(v, system)).Select(v => v.Name).ToList();
        Add("Drive encryption", Encryption(value(FieldKeys.BitLocker), value(FieldKeys.IsEncrypted), system?.Encrypted, others));
        Add("TPM", Tpm(value(FieldKeys.Tpm)));
        Add("Secure Boot", SecureBoot(value(FieldKeys.SecureBoot), value(FieldKeys.OsFamily)));
        Add("Intune compliance", Compliance(value(FieldKeys.ComplianceState)));
        return facts;
    }

    /// <summary>
    /// Whether the drive with the operating system is encrypted. What the agent says about this volume comes first: its
    /// value for the whole device is "on" on Linux as soon as any drive has LUKS. Without an agent, Intune's answer counts.
    /// </summary>
    /// <param name="notEncrypted">Other volumes of the device that are not encrypted: named when the one with the operating system is.</param>
    public static string? Encryption(string? agent, string? intune, bool? systemVolume, IReadOnlyList<string>? notEncrypted = null)
    {
        var on = systemVolume ?? AlertRules.ParseAgentEncryption(agent);
        var method = Text(Object(agent), "method");
        if (on is null) return bool.TryParse(intune, out var encrypted) ? encrypted ? "On" : "Off" : null;
        if (on == true) return (Method(method) is { } name ? $"On ({name})" : "On") + (notEncrypted is { Count: > 0 } ? $", but not {string.Join(", ", notEncrypted)}" : "");
        // Windows names the method of a volume that is encrypted while its protection is suspended or still being set up.
        return BitLocker(method) is not null ? "BitLocker is suspended or not finished" : "Off";
    }

    public static string? Tpm(string? json)
    {
        if (Object(json) is not { } tpm || Bool(tpm, "present") is not { } present) return null;
        if (!present) return "None";
        var version = Text(tpm, "version") ?? "Yes";
        return Bool(tpm, "enabled") == false || Bool(tpm, "activated") == false ? $"{version}, switched off" : version;
    }

    /// <summary>The agent also says "unsupported" for every Mac, which starts securely in its own way.</summary>
    public static string? SecureBoot(string? value, string? osFamily) => value?.Trim().ToLowerInvariant() switch
    {
        "enabled" => "On",
        "disabled" => "Off",
        "unsupported" when !string.Equals(osFamily, nameof(OsFamily.MacOs), StringComparison.OrdinalIgnoreCase) => "Not available",
        _ => null,
    };

    /// <summary>The states of Graph (complianceState).</summary>
    public static string? Compliance(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "compliant" => "Compliant",
        "noncompliant" => "Not compliant",
        "ingraceperiod" => "Not compliant, in the grace period",
        "conflict" => "Policies contradict each other",
        "error" => "Error",
        "configmanager" => "Managed by Configuration Manager",
        _ => null,
    };

    private static string? Method(string? method) => BitLocker(method) is { } cipher ? $"BitLocker, {cipher}" : method is null || Is(method, "None") ? null : method;

    /// <summary>The cipher of a BitLocker volume as Get-BitLockerVolume names it; null for "None" and for other encryption.</summary>
    private static string? BitLocker(string? method) => method?.ToLowerInvariant() switch
    {
        "xtsaes128" => "XTS-AES 128",
        "xtsaes256" => "XTS-AES 256",
        "aes128" or "aes128diffuser" => "AES 128",
        "aes256" or "aes256diffuser" => "AES 256",
        "hardware" => "by the drive itself",
        _ => null,
    };

    private static bool Is(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static JsonElement? Object(string? json)
    {
        if (json?.TrimStart().StartsWith('{') != true) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
        catch (JsonException) { return null; }
    }

    private static string? Text(JsonElement? e, string name) =>
        e is { } o && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString()!.Trim() : null;

    private static bool? Bool(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) ? v.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null } : null;
}
