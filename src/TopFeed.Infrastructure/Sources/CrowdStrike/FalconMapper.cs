using TopFeed.Core.Normalization;
using System.Text.Json;
using TopFeed.Core.Model;
using TopFeed.Core.Software;
using TopFeed.Infrastructure.Sources.Common;

namespace TopFeed.Infrastructure.Sources.CrowdStrike;

/// <summary>Maps Falcon device entities (<c>/devices/entities/devices/v2</c>) and Discover applications.</summary>
public static class FalconMapper
{
    public const string HiddenReason = "hidden in Falcon";

    /// <param name="hidden">Host came from the hidden-hosts query. Network containment is deliberately ignored.</param>
    public static SourceRecord? Map(string integrationId, JsonElement d, bool hidden)
    {
        var aid = d.Str("device_id");
        if (aid is null) return null;
        var lastSeen = d.Date("last_seen");
        var hostname = d.Str("hostname");
        var ip = d.Str("local_ip");
        var ou = d.Array("ou").Select(o => o.ValueKind == JsonValueKind.String ? o.GetString() : null).OfType<string>().ToList();

        var adapters = d.Str("mac_address") is { } mac
            // Falcon reports one primary MAC without adapter classification.
            ? new List<NetworkAdapter> { new(mac, IpAddresses: ip is null ? null : [ip],
                Gateways: d.Str("default_gateway_ip") is { } gateway ? [gateway] : null) }
            : [];

        var fields = new FieldBag(lastSeen)
            .Set(FieldKeys.Hostname, hostname)
            .Set(FieldKeys.Serial, d.Str("serial_number"))
            .Set(FieldKeys.Manufacturer, d.Str("system_manufacturer"))
            .Set(FieldKeys.Model, d.Str("system_product_name"))
            .Set(FieldKeys.OsName, d.Str("os_version"))
            .Set(FieldKeys.OsBuild, d.Str("os_build"))
            .Set(FieldKeys.OsFamily, d.Str("platform_name"))
            .Set(FieldKeys.Domain, d.Str("machine_domain"))
            .Set(FieldKeys.OuPath, OuPath(ou, d.Str("machine_domain")))
            .Set(FieldKeys.IpAddress, ip)
            .Set(FieldKeys.ChassisType, ChassisNormalizer.Normalize(d.Str("chassis_type_desc")))
            .Set("product_type", d.Str("product_type_desc"));

        return new SourceRecord
        {
            Source = SourceKind.CrowdStrike,
            IntegrationId = integrationId,
            RecordId = aid,
            LastSeen = lastSeen,
            Ids = new Identifiers
            {
                Serial = d.Str("serial_number"),
                Manufacturer = d.Str("system_manufacturer"),
                Hostname = hostname,
                FalconAid = aid,
            },
            Fields = fields.Build(),
            Adapters = adapters,
            Disabled = hidden ? new DisableSignal(HiddenReason, d.Date("modified_timestamp")) : null,
        };
    }

    internal static SourceRecord WithZeroTrustScore(SourceRecord r, long score)
    {
        var field = new FieldBag(r.LastSeen).Set(FieldKeys.ZeroTrustScore, score).Build();
        return r with { Fields = r.Fields.Concat(field).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal) };
    }

    /// <summary>
    /// The OU as Active Directory gives it ("ou=clients,dc=corp,dc=example,dc=ch"). Falcon names only the OUs; the domain
    /// part comes from the machine's DNS domain. Without one (a NetBIOS name or none) the OUs stand alone.
    /// </summary>
    private static string? OuPath(IReadOnlyList<string> ous, string? domain)
    {
        if (ous.Count == 0) return null;
        var parts = ous.Select(o => "ou=" + o);
        if (domain?.Trim().Trim('.') is { } dns && dns.Contains('.'))
            parts = parts.Concat(dns.Split('.', StringSplitOptions.RemoveEmptyEntries).Select(l => "dc=" + l));
        return string.Join(',', parts).ToLowerInvariant();
    }

    /// <summary>Discover application row → (aid, item). The AID sits in <c>host.aid</c> (fallback <c>host.id</c>).</summary>
    public static (string Aid, SoftwareItem Item)? MapApplication(JsonElement a)
    {
        var host = a.Prop("host");
        var aid = host?.Str("aid") ?? host?.Str("id");
        var name = a.Str("name");
        if (aid is null || name is null) return null;
        var arch = a.Str("architectures")
            ?? a.Array("architectures").Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
        return (aid, new SoftwareItem(name, a.Str("version"), a.Str("vendor"), Architecture: arch, InstalledOn: InstallDate.Read(a.Str("installation_timestamp"))));
    }
}
