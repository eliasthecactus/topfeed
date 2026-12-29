using TopFeed.Core.Normalization;
using System.Text.Json;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Sources.Common;

namespace TopFeed.Infrastructure.Sources.Intune;

/// <summary>Maps Graph v1.0 <c>managedDevice</c> objects.</summary>
public static class IntuneMapper
{
    /// <summary>Properties always requested.</summary>
    public static readonly string[] SelectCore =
    [
        "id", "deviceName", "serialNumber", "imei", "meid", "manufacturer", "model", "operatingSystem", "osVersion",
        "lastSyncDateTime", "managedDeviceOwnerType", "azureADDeviceId", "wiFiMacAddress", "userPrincipalName",
        "complianceState", "isEncrypted",
    ];

    /// <summary>
    /// Properties whose availability on v1.0 is not certain; dropped automatically if Graph rejects the $select. A tablet in
    /// a real tenant had a managementState, but no deviceType and no chassisType.
    /// </summary>
    public static readonly string[] SelectOptional = ["joinType", "deviceType", "managementState", "chassisType", "partnerReportedThreatState"];

    /// <summary>
    /// The record with the notes of its device as description. Notes that could not be read are marked as such, so the
    /// stored ones stay.
    /// </summary>
    internal static SourceRecord WithNotes(SourceRecord r, IntuneNotes.Result notes)
    {
        if (notes.Unread.Contains(r.RecordId)) return r with { UnreadFields = [FieldKeys.Description] };
        var text = new FieldBag(r.LastSeen).SetText(FieldKeys.Description, notes.Notes.GetValueOrDefault(r.RecordId)).Build();
        return text.Count == 0 ? r : r with { Fields = r.Fields.Concat(text).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal) };
    }

    private static readonly HashSet<string> DisableStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "retirePending", "retireIssued", "wipePending", "wipeIssued", "wiped",
    };

    /// <summary>
    /// The risk level of the security partner connected to Intune. The other states (unknown, activated, deactivated,
    /// unresponsive, misconfigured) are about the connection to the partner and say nothing about the risk.
    /// </summary>
    private static string? RiskLevel(string? state) => state?.ToLowerInvariant() switch
    {
        "secured" => "secured",
        "lowseverity" => "low",
        "mediumseverity" => "medium",
        "highseverity" => "high",
        "compromised" => "compromised",
        _ => null,
    };

    public static SourceRecord? Map(string integrationId, JsonElement d)
    {
        var id = d.Str("id");
        if (id is null) return null;
        var lastSync = d.Date("lastSyncDateTime");
        var name = d.Str("deviceName");
        var managementState = d.Str("managementState");

        var imeis = new[] { d.Str("imei"), d.Str("meid") }.OfType<string>().Select(s => s.Replace(" ", "")).Where(s => s.Length > 0).Distinct().ToList();
        var adapters = d.Str("wiFiMacAddress") is { } wifi
            ? new List<NetworkAdapter> { new(wifi, AdapterType.Wifi, Description: "Wi-Fi") }
            : [];

        var fields = new FieldBag(lastSync)
            .Set(FieldKeys.Hostname, name)
            .Set(FieldKeys.Manufacturer, d.Str("manufacturer"))
            .Set(FieldKeys.Model, d.Str("model"))
            .Set(FieldKeys.Serial, d.Str("serialNumber"))
            .Set(FieldKeys.OsName, d.Str("operatingSystem"))
            .Set(FieldKeys.OsVersion, d.Str("osVersion"))
            .Set(FieldKeys.PrimaryUser, d.Str("userPrincipalName"))
            .Set(FieldKeys.ComplianceState, d.Str("complianceState"))
            .Set(FieldKeys.IsEncrypted, d.Bool("isEncrypted"))
            .Set(FieldKeys.RiskLevel, RiskLevel(d.Str("partnerReportedThreatState")))
            .Set(FieldKeys.DeviceType, d.Str("deviceType"))
            .Set(FieldKeys.ChassisType, ChassisNormalizer.Normalize(d.Str("chassisType")))
            .Set("join_type", d.Str("joinType"))
            .Set("management_state", managementState);

        return new SourceRecord
        {
            Source = SourceKind.Intune,
            IntegrationId = integrationId,
            RecordId = id,
            LastSeen = lastSync,
            Ownership = d.Str("managedDeviceOwnerType")?.ToLowerInvariant() switch
            {
                "company" => Ownership.Corporate,
                "personal" => Ownership.Personal,
                _ => Ownership.Unknown,
            },
            Ids = new Identifiers
            {
                Serial = d.Str("serialNumber"),
                Manufacturer = d.Str("manufacturer"),
                Imeis = imeis,
                Hostname = name,
                EntraDeviceId = d.Str("azureADDeviceId"),
                IntuneDeviceId = id,
            },
            Fields = fields.Build(),
            Adapters = adapters,
            Disabled = managementState is not null && DisableStates.Contains(managementState)
                ? new DisableSignal($"Intune management state '{managementState}'", null)
                : null,
        };
    }
}
