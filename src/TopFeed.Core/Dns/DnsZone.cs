using System.Net;
using System.Net.Sockets;

namespace TopFeed.Core.Dns;

/// <summary>The kinds of entries that lead from a name to a machine.</summary>
public enum DnsType { A, AAAA, CNAME }

/// <summary>An entry of a DNS zone.</summary>
/// <param name="Name">The full name, in lower case and without the dot at its end.</param>
/// <param name="Value">The address (<see cref="DnsAddress.Normalize"/>), or for a CNAME the full name it points to.</param>
/// <param name="Dynamic">A device or the DHCP server registered it. Such an entry only leads on from a CNAME; it is nothing a person decided.</param>
public sealed record DnsEntry(string Name, DnsType Type, string Value, bool Dynamic = false);

public sealed record DnsZone(string Name, IReadOnlyList<DnsEntry> Entries)
{
    /// <summary>
    /// One zone for each name, with the entries of all that have it: a zone can be in two parts of the directory after it was
    /// moved, and a proxy sends a large one in pieces.
    /// </summary>
    public static List<DnsZone> Merge(IEnumerable<DnsZone> zones) => zones.GroupBy(z => z.Name, StringComparer.Ordinal)
        .Select(g => new DnsZone(g.Key, [.. g.SelectMany(z => z.Entries).Distinct()])).OrderBy(z => z.Name, StringComparer.Ordinal).ToList();
}

/// <summary>What one integration read from DNS.</summary>
/// <param name="IsComplete">False when something could not be read: a zone that is missing here may still exist.</param>
public sealed record DnsReading(IReadOnlyList<DnsZone> Zones, bool IsComplete);

/// <summary>A name in DNS that leads to a device.</summary>
/// <param name="PointsTo">The address, or the name a CNAME points to.</param>
/// <param name="Integration">ID of the integration that read the zone.</param>
public sealed record DeviceDnsName(string Name, DnsType Type, string PointsTo, string Zone, string Integration)
{
    /// <summary>The longest list of names that is written to one field.</summary>
    public const int MaxText = 1000;

    /// <summary>The names as one value: those with an address, or the aliases (CNAME). Null without any.</summary>
    public static string? Text(IEnumerable<DeviceDnsName> names, bool aliases)
    {
        var text = string.Join(", ", names.Where(n => n.Type == DnsType.CNAME == aliases).Select(n => n.Name).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
        if (text.Length == 0) return null;
        if (text.Length <= MaxText) return text;
        var cut = text.LastIndexOf(", ", MaxText - 5, StringComparison.Ordinal);
        return text[..(cut > 0 ? cut : MaxText - 5)] + ", ...";
    }
}

public static class DnsAddress
{
    /// <summary>
    /// An address in the one form it is compared in; null for a text that is none, and for addresses that say nothing about a
    /// machine because every one has them (127.0.0.1, 169.254.x.x, fe80::).
    /// </summary>
    public static string? Normalize(string? text)
    {
        // Some sources add the length of the network (10.0.0.5/24), some the adapter (fe80::1%12).
        if (!IPAddress.TryParse(text?.Trim().Split('/', '%')[0], out var ip)) return null;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip) || ip.IsIPv6LinkLocal || ip.IsIPv6Multicast || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)) return null;
        if (ip.AddressFamily == AddressFamily.InterNetwork && ip.GetAddressBytes() is [169, 254, ..] or [0, ..]) return null;
        return ip.ToString();
    }

    public static bool IsIn(string address, IEnumerable<string> ranges) =>
        IPAddress.TryParse(address, out var ip) && ranges.Any(r => IPNetwork.TryParse(r, out var net) && net.Contains(ip));
}
