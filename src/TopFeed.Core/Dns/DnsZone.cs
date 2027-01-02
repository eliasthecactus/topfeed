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
    /// How many more entries the account could see but not read. In Active Directory that is the default for what computers
    /// register themselves, so it is no error.
    /// </summary>
    public int Unreadable { get; init; }

    /// <summary>
    /// One zone for each name, with the entries of all that have it: a zone can be in two parts of the directory after it was
    /// moved, and a proxy sends a large one in pieces.
    /// </summary>
    public static List<DnsZone> Merge(IEnumerable<DnsZone> zones) => zones.GroupBy(z => z.Name, StringComparer.Ordinal)
        .Select(g => new DnsZone(g.Key, [.. g.SelectMany(z => z.Entries).Distinct()]) { Unreadable = g.Sum(z => z.Unreadable) }).OrderBy(z => z.Name, StringComparer.Ordinal).ToList();
}

/// <summary>What one integration read from DNS.</summary>
/// <param name="IsComplete">False when something could not be read: a zone that is missing here may still exist.</param>
public sealed record DnsReading(IReadOnlyList<DnsZone> Zones, bool IsComplete);

/// <summary>The static names of a zone that were not in it when it was read for the first time.</summary>
/// <param name="Since">When each was read first.</param>
/// <param name="Unread">Names that were missing in the last reading, which was incomplete: they are no news when they are back.</param>
public sealed record DnsNews(IReadOnlyDictionary<string, DateTimeOffset> Since, IReadOnlyList<string> Unread)
{
    /// <summary>After this time a name is none that is new any more.</summary>
    public static readonly TimeSpan Kept = TimeSpan.FromDays(90);

    /// <summary>
    /// The news after another reading of the zone. Only the name counts: one that gets another address is not new, and one
    /// a device registered itself is nothing a person added. Null without any.
    /// </summary>
    public static DnsNews? After(DnsNews? news, IReadOnlyList<DnsEntry> before, IReadOnlyList<DnsEntry> read, bool isComplete, DateTimeOffset now)
    {
        static HashSet<string> Names(IReadOnlyList<DnsEntry> entries) => entries.Where(e => !e.Dynamic).Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
        var names = Names(read);
        var known = Names(before);
        known.UnionWith(news?.Unread ?? []);
        var since = (news?.Since ?? new Dictionary<string, DateTimeOffset>()).Where(n => now - n.Value < Kept && (names.Contains(n.Key) || !isComplete)).ToDictionary(StringComparer.Ordinal);
        foreach (var name in names.Where(n => !known.Contains(n))) since.TryAdd(name, now);
        List<string> unread = isComplete ? [] : [.. known.Except(names).Order(StringComparer.Ordinal)];
        return since.Count + unread.Count == 0 ? null : new DnsNews(since, unread);
    }
}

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
