using System.Buffers.Binary;
using System.Net;
using System.Text;
using Novell.Directory.Ldap;
using TopFeed.Core.Dns;

namespace TopFeed.Sources.ActiveDirectory;

/// <summary>Searches one level of the directory. A base that does not exist, or that the account cannot see, has no entries.</summary>
internal delegate Task<List<LdapEntry>> DirectorySearch(string baseDn, int scope, string filter, string[] attributes);

/// <summary>
/// The DNS zones that Active Directory stores. A DNS server of Windows keeps them as objects in the directory, so they are read
/// over the same connection as the computers and need no access to the DNS server itself. Every zone the domain controller has
/// is read, in whichever part of the directory it is: for the domain, for the forest, or for chosen servers.
/// </summary>
internal static class AdDns
{
    // Every object, because a filter on the class or on a value leaves out without a word what the account cannot read.
    private const string ZoneFilter = "(objectClass=dnsZone)", NodeFilter = "(objectClass=*)";
    // Kinds of zones in the property with the number 1. A stub or forwarder only says who else to ask.
    private const uint ZoneTypeProperty = 1, PrimaryZone = 1, SecondaryZone = 2;
    /// <summary>The entry belongs to the zone. Lower ranks are hints about other servers.</summary>
    private const byte ZoneRank = 0xF0;

    public sealed record ZoneObject(string Name, string Dn);

    /// <summary>The zones with names of machines, in every part of the directory this domain controller holds.</summary>
    public static async Task<List<ZoneObject>> ZonesAsync(DirectorySearch search)
    {
        var root = (await search("", LdapConnection.ScopeBase, "(objectClass=*)", ["namingContexts"]).ConfigureAwait(false)).FirstOrDefault();
        var partitions = root?.GetAttributeSet().TryGetAttribute("namingContexts", out var contexts) == true ? contexts.StringValueArray : [];
        var zones = new List<ZoneObject>();
        foreach (var partition in partitions)
        {
            if (partition.StartsWith("CN=", StringComparison.OrdinalIgnoreCase)) continue; // configuration and schema
            // Until Windows Server 2003 all zones were under CN=System, and the scope "Windows 2000" still puts them there.
            foreach (var container in new[] { $"CN=MicrosoftDNS,{partition}", $"CN=MicrosoftDNS,CN=System,{partition}" })
                foreach (var e in await search(container, LdapConnection.ScopeOne, ZoneFilter, ["dc", "name", "dNSProperty"]).ConfigureAwait(false))
                    if (NameOf(e)?.ToLowerInvariant() is { } name && IsWanted(name) && HoldsEntries(e)) zones.Add(new(name, e.Dn));
        }
        return zones;
    }

    /// <summary>
    /// A zone with its entries; null when the account sees the zone but can read nothing in it. Each entry has permissions of
    /// its own: an ordinary account often cannot read what computers registered, nor every entry made by hand. Those only count
    /// as unreadable.
    /// </summary>
    public static async Task<DnsZone?> ReadAsync(DirectorySearch search, ZoneObject zone)
    {
        var nodes = await search(zone.Dn, LdapConnection.ScopeOne, NodeFilter, ["dc", "name", "dnsRecord", "dNSTombstoned"]).ConfigureAwait(false);
        var entries = new List<DnsEntry>();
        var (readable, unreadable) = (false, 0);
        foreach (var node in nodes)
        {
            var attributes = node.GetAttributeSet();
            // Without any attribute it is one the account may not read. Its name is still in its path.
            var hidden = attributes.Count == 0;
            readable |= !hidden;
            if ((hidden ? NameInPath(node.Dn) : NameOf(node))?.ToLowerInvariant() is not { } relative) continue;
            var name = relative == "@" ? zone.Name : $"{relative}.{zone.Name}";
            if (!IsWanted(name)) continue;
            if (hidden) unreadable++;
            else if (attributes.TryGetAttribute("dnsRecord", out var records) && !IsDeleted(attributes))
                entries.AddRange(records.ByteValueArray.Select(r => Parse(name, r)).OfType<DnsEntry>());
        }
        // Every zone has at least an entry for itself, with its name server.
        if (!readable) return null;
        return new(zone.Name, [.. entries.Distinct().OrderBy(e => e.Name, StringComparer.Ordinal).ThenBy(e => e.Type).ThenBy(e => e.Value, StringComparer.Ordinal)]) { Unreadable = unreadable };
    }

    /// <summary>A deleted entry stays in the directory for some days.</summary>
    private static bool IsDeleted(LdapAttributeSet attributes) =>
        attributes.TryGetAttribute("dNSTombstoned", out var deleted) && string.Equals(deleted.StringValue, "TRUE", StringComparison.OrdinalIgnoreCase);

    /// <summary>"srv01" of "DC=srv01,DC=corp.example.com,CN=MicrosoftDNS,…".</summary>
    private static string? NameInPath(string dn)
    {
        var (start, end) = (dn.IndexOf('=') + 1, dn.IndexOf(','));
        return start > 0 && end > start ? dn[start..end] : null;
    }

    /// <summary>
    /// One value of the attribute dnsRecord ([MS-DNSP] 2.3.2.2); null for an entry of another kind (mail, name servers and so
    /// on) or one that cannot be read.
    /// </summary>
    internal static DnsEntry? Parse(string name, ReadOnlySpan<byte> record)
    {
        const int header = 24;
        if (record.Length < header) return null;
        var length = BinaryPrimitives.ReadUInt16LittleEndian(record);
        if (record[5] != ZoneRank || record.Length < header + length) return null;
        var data = record.Slice(header, length);
        // The hour of the last registration. An entry someone made by hand has none.
        var dynamic = BinaryPrimitives.ReadUInt32LittleEndian(record[20..]) != 0;
        return BinaryPrimitives.ReadUInt16LittleEndian(record[2..]) switch
        {
            1 when length == 4 && DnsAddress.Normalize(new IPAddress(data).ToString()) is { } v4 => new(name, DnsType.A, v4, dynamic),
            28 when length == 16 && DnsAddress.Normalize(new IPAddress(data).ToString()) is { } v6 => new(name, DnsType.AAAA, v6, dynamic),
            5 when Name(data) is { } target && target != name => new(name, DnsType.CNAME, target, dynamic),
            _ => null,
        };
    }

    /// <summary>A name as the directory stores it: its length, the number of its parts, then each part after its own length.</summary>
    private static string? Name(ReadOnlySpan<byte> data)
    {
        if (data.Length < 3) return null;
        var parts = new List<string>(data[1]);
        var rest = data[2..];
        for (var n = data[1]; n > 0; n--)
        {
            if (rest.Length == 0 || rest[0] == 0 || rest.Length < 1 + rest[0]) return null;
            parts.Add(Encoding.UTF8.GetString(rest.Slice(1, rest[0])));
            rest = rest[(1 + rest[0])..];
        }
        return parts.Count == 0 ? null : string.Join('.', parts).ToLowerInvariant();
    }

    private static string? NameOf(LdapEntry e)
    {
        var attributes = e.GetAttributeSet();
        var name = attributes.TryGetAttribute("dc", out var dc) ? dc.StringValue : attributes.TryGetAttribute("name", out var n) ? n.StringValue : null;
        // A line break is in the name of an object that two domain controllers created at the same time; the other one counts.
        return string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl) ? null : name.Trim().TrimEnd('.');
    }

    /// <summary>
    /// Left out: reverse zones (they only repeat addresses), what DNS and Active Directory keep for themselves, and names with an
    /// underscore in front, which are for services and not for machines (_msdcs, _dmarc, _ldap._tcp).
    /// </summary>
    private static bool IsWanted(string name)
    {
        if (name.Length == 0 || name.StartsWith("..", StringComparison.Ordinal) || name is "rootdnsservers" or "trustanchors") return false;
        var labels = name.Split('.');
        return !labels.Any(l => l.StartsWith('_')) && labels[0] is not ("domaindnszones" or "forestdnszones") && labels[^1] != "arpa";
    }

    private static bool HoldsEntries(LdapEntry zone)
    {
        if (!zone.GetAttributeSet().TryGetAttribute("dNSProperty", out var properties)) return true;
        foreach (var p in properties.ByteValueArray)
            if (p.Length >= 24 && BinaryPrimitives.ReadUInt32LittleEndian(p.AsSpan(16)) == ZoneTypeProperty)
                return BinaryPrimitives.ReadUInt32LittleEndian(p.AsSpan(20)) is PrimaryZone or SecondaryZone;
        return true;
    }
}
