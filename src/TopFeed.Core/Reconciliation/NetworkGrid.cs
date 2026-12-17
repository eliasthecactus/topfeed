using System.Security.Cryptography;
using System.Text;
using TopFeed.Core.Model;

namespace TopFeed.Core.Reconciliation;

/// <summary>One row of the "network" grid on a hardware asset: one network adapter with what its sources know about it.</summary>
public sealed record NetworkAdapterRow(string Mac, string Type, string? Description, string? IpAddresses, string Source,
    string? Gateways = null, string? DnsServers = null, string? Dhcp = null, string? Network = null);

/// <summary>
/// Builds the grid that lists the network adapters of a device on its asset: one row per adapter, as on the device page
/// (<see cref="AdapterList"/>). Written only when a row changes; a row is known by its MAC address (<see cref="RowKey"/>),
/// so a new IP address updates that one row.
/// </summary>
public static class NetworkGrid
{
    /// <summary>The columns that tell the rows apart: a row whose other values change is updated, not replaced.</summary>
    public static readonly IReadOnlyList<string> RowKey = ["mac"];

    /// <summary>"Ethernet", "Wifi", "Virtual"; "Ethernet (virtual)" for an adapter the source marks as not physical.</summary>
    public static string TypeText(NetworkAdapter a) =>
        a.Type.ToString() + (a.IsPhysical == false && a.Type != AdapterType.Virtual ? " (virtual)" : "");

    public static IReadOnlyList<NetworkAdapterRow> Rows(IEnumerable<ReportedAdapter> adapters) =>
        AdapterList.Merge(adapters).Select(m => new NetworkAdapterRow(m.Adapter.Mac, TypeText(m.Adapter), m.Adapter.Description,
            Join(m.Adapter.IpAddresses), string.Join(", ", m.Sources.Select(SourcesGridBuilder.DisplayName).Order(StringComparer.Ordinal)),
            Join(m.Adapter.Gateways), Join(m.Adapter.DnsServers), m.Adapter.Dhcp switch { true => "Yes", false => "No", null => null }, m.Adapter.Network)).ToList();

    public static IReadOnlyDictionary<string, string?> ToTopdesk(NetworkAdapterRow r) => new Dictionary<string, string?>
    {
        ["mac"] = r.Mac, ["type"] = r.Type, ["description"] = r.Description, ["ip_addresses"] = r.IpAddresses, ["source"] = r.Source,
        ["gateway"] = r.Gateways, ["dns_servers"] = r.DnsServers, ["dhcp"] = r.Dhcp, ["network"] = r.Network,
    };

    private static string? Join(IReadOnlyList<string>? values) => values is { Count: > 0 } ? string.Join(", ", values) : null;

    public static string Hash(string gridFieldId, IReadOnlyList<NetworkAdapterRow> rows)
    {
        // The network is added only where there is one: the other rows keep the hash they were written with.
        var text = gridFieldId + "\n" + string.Join("\n", rows.Select(r => string.Join("\u001f", r.Mac, r.Type, r.Description, r.IpAddresses, r.Source, r.Gateways, r.DnsServers, r.Dhcp)
            + (r.Network is null ? "" : "\u001f" + r.Network)));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];
    }
}
