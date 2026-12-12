using System.Security.Cryptography;
using System.Text;
using TopFeed.Core.Model;
using TopFeed.Core.Normalization;

namespace TopFeed.Core.Reconciliation;

/// <summary>One row of the "network" grid on a hardware asset: one network adapter as one source reports it.</summary>
public sealed record NetworkAdapterRow(string Mac, string Type, string? Description, string? IpAddresses, string Source);

/// <summary>
/// Builds the grid that lists the network adapters of a device on its asset. An adapter that two records of the same
/// source report (an agent registered again, say) is listed once; two sources that report it give two rows, as on the
/// device page. Written only when a row changes.
/// </summary>
public static class NetworkGrid
{
    /// <summary>"Ethernet", "Wifi", "Virtual"; "Ethernet (virtual)" for an adapter the source marks as not physical.</summary>
    public static string TypeText(NetworkAdapter a) =>
        a.Type.ToString() + (a.IsPhysical == false && a.Type != AdapterType.Virtual ? " (virtual)" : "");

    public static IReadOnlyList<NetworkAdapterRow> Rows(IEnumerable<(NetworkAdapter Adapter, string Source)> adapters) =>
        adapters
            .Select(x => (Mac: MacAddressNormalizer.Normalize(x.Adapter.Mac), x.Adapter, x.Source))
            .Where(x => x.Mac is not null)
            .DistinctBy(x => (x.Source, x.Mac))
            .Select(x => new NetworkAdapterRow(x.Mac!, TypeText(x.Adapter), string.IsNullOrWhiteSpace(x.Adapter.Description) ? null : x.Adapter.Description.Trim(),
                x.Adapter.IpAddresses is { Count: > 0 } ips ? string.Join(", ", ips) : null, x.Source))
            // Physical adapters first, then by address.
            .OrderBy(r => r.Type.Contains("irtual", StringComparison.Ordinal) ? 1 : 0)
            .ThenBy(r => r.Mac, StringComparer.Ordinal).ThenBy(r => r.Source, StringComparer.Ordinal)
            .ToList();

    public static IReadOnlyDictionary<string, string?> ToTopdesk(NetworkAdapterRow r) => new Dictionary<string, string?>
    {
        ["mac"] = r.Mac, ["type"] = r.Type, ["description"] = r.Description, ["ip_addresses"] = r.IpAddresses, ["source"] = r.Source,
    };

    public static string Hash(string gridFieldId, IReadOnlyList<NetworkAdapterRow> rows)
    {
        var text = gridFieldId + "\n" + string.Join("\n", rows.Select(r => string.Join("\u001f", r.Mac, r.Type, r.Description, r.IpAddresses, r.Source)));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];
    }
}
