using System.Security.Cryptography;
using System.Text;
using TopFeed.Core.Model;

namespace TopFeed.Core.Reconciliation;

/// <summary>One row of the "sources" grid on a hardware asset: where the device is known.</summary>
public sealed record SourceGridRow(string Source, string Integration, string RecordId, string? Name, string Link, string? Since, string? Details, string? Url);

/// <summary>
/// Builds the grid that tells a TOPdesk operator in which systems a device exists. The last-seen date is left out on
/// purpose: it changes daily and would cause one TOPdesk write per device per day.
/// </summary>
public static class SourcesGridBuilder
{
    public static string DisplayName(SourceKind kind) => kind switch
    {
        SourceKind.PushAgent => "Push agent",
        SourceKind.ActiveDirectory => "Active Directory",
        SourceKind.CrowdStrike => "CrowdStrike Falcon",
        SourceKind.VCenter => "vCenter",
        SourceKind.TenableOt => "Tenable OT Security",
        _ => kind.ToString(),
    };

    public static SourceGridRow Row(SourceRecord r, string integrationName, string? baseUrl, bool weakLink, DateTimeOffset firstSeen) =>
        new(DisplayName(r.Source), integrationName, r.RecordId, r.Ids.Hostname ?? r.Field(FieldKeys.Hostname) ?? r.Field(FieldKeys.VmName),
            weakLink ? "by name" : "by identifier", firstSeen.UtcDateTime.ToString("yyyy-MM-dd"), Details(r), Url(r, baseUrl));

    private static string? Details(SourceRecord r)
    {
        string? Part(string label, string? value) => string.IsNullOrWhiteSpace(value) ? null : $"{label}: {value}";
        var parts = r.Source switch
        {
            SourceKind.ActiveDirectory => new[] { Part("Domain", r.Field(FieldKeys.Domain)), Part("OU", r.Field(FieldKeys.OuPath)) },
            SourceKind.VCenter => [Part("VM", r.Field(FieldKeys.VmName)), Part("Host", r.Field(FieldKeys.HypervisorHost)), Part("Cluster", r.Field(FieldKeys.Cluster))],
            SourceKind.Azure => [Part("VM", r.Field(FieldKeys.VmName)), Part("Subscription", r.Field(FieldKeys.AzureSubscription)), Part("Resource group", r.Field(FieldKeys.AzureResourceGroup)), Part("Region", r.Field(FieldKeys.AzureRegion))],
            SourceKind.Intune => [Part("Join type", r.Field("join_type")), Part("Management", r.Field("management_state"))],
            SourceKind.CrowdStrike => [Part("Type", r.Field("product_type"))],
            SourceKind.SentinelOne => [Part("Site", r.Field("s1_site")), Part("State", r.Field("s1_state"))],
            SourceKind.TenableOt => [Part("Type", r.Field(FieldKeys.OtAssetType)), Part("Purdue level", r.Field(FieldKeys.PurdueLevel))],
            _ => [],
        };
        var text = string.Join(", ", parts.Where(p => p is not null));
        if (r.Disabled is { } d) text = (text.Length > 0 ? text + ", " : "") + d.Reason;
        return text.Length > 0 ? text : null;
    }

    /// <summary>
    /// Link to the record in its system, where one can be built from what TopFeed knows. Intune: the device page.
    /// CrowdStrike: the host page of the console that belongs to the API region. vCenter: the vSphere client (a link
    /// to the VM itself would need the vCenter instance ID). Azure: the VM in the portal. SentinelOne and Tenable OT Security:
    /// the console, because their links to one device are not documented.
    /// </summary>
    private static string? Url(SourceRecord r, string? baseUrl) => r.Source switch
    {
        SourceKind.Intune => "https://intune.microsoft.com/#view/Microsoft_Intune_Devices/DeviceSettingsMenuBlade/~/overview/mdmDeviceId/" + Uri.EscapeDataString(r.RecordId),
        SourceKind.CrowdStrike => FalconConsole(baseUrl) + "/hosts/hosts/host/" + Uri.EscapeDataString(r.RecordId),
        SourceKind.VCenter when Uri.TryCreate(baseUrl, UriKind.Absolute, out var u) => $"https://{u.Authority}/ui/",
        SourceKind.SentinelOne or SourceKind.TenableOt when Uri.TryCreate(baseUrl, UriKind.Absolute, out var c) => $"https://{c.Authority}/",
        SourceKind.Azure when r.Field(FieldKeys.AzureResourceId) is { } id && id.StartsWith('/') => "https://portal.azure.com/#resource" + id,
        _ => null,
    };

    /// <summary>api.crowdstrike.com → falcon.crowdstrike.com, api.eu-1.crowdstrike.com → falcon.eu-1.crowdstrike.com.</summary>
    private static string FalconConsole(string? apiBase)
    {
        if (Uri.TryCreate(apiBase, UriKind.Absolute, out var u) && u.Host.StartsWith("api.", StringComparison.OrdinalIgnoreCase))
            return "https://falcon." + u.Host[4..];
        return "https://falcon.crowdstrike.com";
    }

    public static IReadOnlyList<SourceGridRow> Order(IEnumerable<SourceGridRow> rows) =>
        rows.OrderBy(r => r.Source, StringComparer.Ordinal).ThenBy(r => r.Integration, StringComparer.Ordinal).ThenBy(r => r.RecordId, StringComparer.Ordinal).ToList();

    /// <summary>The columns that tell the rows apart: one row per source record.</summary>
    public static readonly IReadOnlyList<string> RowKey = ["source", "integration", "record_id"];

    public static IReadOnlyDictionary<string, string?> ToTopdesk(SourceGridRow r) => new Dictionary<string, string?>
    {
        ["source"] = r.Source, ["integration"] = r.Integration, ["record_id"] = r.RecordId, ["name"] = r.Name,
        ["link"] = r.Link, ["since"] = r.Since, ["details"] = r.Details, ["url"] = r.Url,
    };

    public static string Hash(string gridFieldId, IReadOnlyList<SourceGridRow> rows)
    {
        var text = gridFieldId + "\n" + string.Join("\n", rows.Select(r => string.Join("\u001f", r.Source, r.Integration, r.RecordId, r.Name, r.Link, r.Since, r.Details, r.Url)));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];
    }
}
