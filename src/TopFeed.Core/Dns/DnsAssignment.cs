namespace TopFeed.Core.Dns;

/// <summary>An address a machine was seen with.</summary>
/// <param name="Steady">
/// The machine keeps the address, or it is a server. A notebook gets another address every day, and at home one that also
/// exists in the company: what DNS says about such an address is not about the notebook.
/// </param>
public sealed record SeenAddress(string Address, DateTimeOffset At, bool Steady);

/// <summary>A machine that TopFeed knows, with an asset in TOPdesk or without.</summary>
/// <param name="Hostname">Without the domain, in lower case.</param>
/// <param name="FullNames">Its names with the domain, in lower case.</param>
public sealed record DnsMachine(Guid Id, bool IsAsset, string? Hostname, IReadOnlyCollection<string> FullNames, IReadOnlyList<SeenAddress> Addresses);

/// <summary>A zone, and the integration that read it.</summary>
public sealed record SourceZone(string Integration, DnsZone Zone);

/// <summary>
/// Finds the machine each name in DNS leads to: an entry with an address belongs to the machine that has the address, a CNAME
/// is followed to its end through all zones. A name that could belong to two machines belongs to none.
/// </summary>
public sealed class DnsAssignment
{
    /// <summary>An address seen so much earlier than on another machine has moved there.</summary>
    public static readonly TimeSpan Outdated = TimeSpan.FromDays(7);
    /// <summary>So many CNAMEs in a row are followed. More is a mistake, often a circle.</summary>
    private const int MaxSteps = 10;

    private readonly ILookup<string, (string Integration, DnsEntry Entry)> _entries;
    private readonly Dictionary<string, List<(DnsMachine Machine, SeenAddress Seen)>> _byAddress;
    private readonly ILookup<string, DnsMachine> _byFullName;
    private readonly ILookup<string, DnsMachine> _byHostname;
    private readonly HashSet<string> _zones;

    private DnsAssignment(IReadOnlyList<SourceZone> zones, IReadOnlyList<DnsMachine> machines)
    {
        _entries = zones.SelectMany(z => z.Zone.Entries.Select(e => (z.Integration, Entry: e))).ToLookup(e => e.Entry.Name, StringComparer.Ordinal);
        _byAddress = machines.SelectMany(m => m.Addresses.Select(a => (Machine: m, Seen: a))).GroupBy(x => x.Seen.Address, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => Current(g.ToList()), StringComparer.Ordinal);
        _byFullName = machines.Where(m => m.IsAsset).SelectMany(m => m.FullNames.Distinct(StringComparer.Ordinal).Select(n => (Name: n, Machine: m))).ToLookup(x => x.Name, x => x.Machine, StringComparer.Ordinal);
        _byHostname = machines.Where(m => m.Hostname is not null).ToLookup(m => m.Hostname!, StringComparer.Ordinal);
        _zones = zones.Select(z => z.Zone.Name).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>The names of each asset that has any, in a fixed order.</summary>
    public static Dictionary<Guid, List<DeviceDnsName>> Assign(IReadOnlyList<SourceZone> zones, IReadOnlyList<DnsMachine> machines)
    {
        var dns = new DnsAssignment(zones, machines);
        // The same zone can come from two domain controllers: each of its entries counts once.
        var names = new Dictionary<Guid, Dictionary<(string, DnsType, string), DeviceDnsName>>();
        foreach (var (integration, zone) in zones)
            foreach (var e in zone.Entries.Where(e => e.Type == DnsType.CNAME || !e.Dynamic))
                foreach (var device in e.Type == DnsType.CNAME ? dns.Follow(e, integration) : dns.Owner(e) is { } owner ? [owner] : [])
                {
                    if (!names.TryGetValue(device, out var list)) names[device] = list = [];
                    list.TryAdd((e.Name, e.Type, e.Value), new(e.Name, e.Type, e.Value, zone.Name, integration));
                }
        return names.ToDictionary(n => n.Key, n => n.Value.Values.OrderBy(x => x.Name, StringComparer.Ordinal).ThenBy(x => x.Type).ThenBy(x => x.PointsTo, StringComparer.Ordinal).ToList());
    }

    private static List<(DnsMachine Machine, SeenAddress Seen)> Current(List<(DnsMachine Machine, SeenAddress Seen)> seen)
    {
        // A record that is not linked yet can be a device that is there already: then it is no second machine.
        var assets = seen.Where(s => s.Machine.IsAsset && s.Machine.Hostname is not null).Select(s => s.Machine.Hostname).ToHashSet(StringComparer.Ordinal);
        seen.RemoveAll(s => !s.Machine.IsAsset && assets.Contains(s.Machine.Hostname));
        if (seen.Where(s => s.Seen.Steady).Select(s => (DateTimeOffset?)s.Seen.At).Max() is { } newest) seen.RemoveAll(s => s.Seen.At < newest - Outdated);
        return seen;
    }

    /// <summary>The asset with the address of an entry; null when nobody has it, or when it is not clear who does.</summary>
    private Guid? Owner(DnsEntry entry)
    {
        if (!_byAddress.TryGetValue(entry.Value, out var seen)) return null;
        // An entry with the name of a machine is about this machine, also when another one has the address too.
        var label = entry.Name.Split('.')[0];
        var named = seen.Where(s => s.Machine.Hostname == label).ToList();
        var machines = (named.Count > 0 ? named : seen.Where(s => s.Seen.Steady)).Select(s => s.Machine).DistinctBy(m => m.Id).Take(2).ToList();
        return machines is [{ IsAsset: true } only] ? only.Id : null;
    }

    /// <summary>The assets at the end of a CNAME. There are several when the last name has several addresses.</summary>
    private IEnumerable<Guid> Follow(DnsEntry alias, string integration)
    {
        var name = alias.Value;
        var passed = new HashSet<string>(StringComparer.Ordinal) { alias.Name };
        for (var step = 0; step < MaxSteps && passed.Add(name); step++)
        {
            var entries = Find(name, integration);
            if (entries.FirstOrDefault(e => e.Type == DnsType.CNAME) is { } next)
            {
                name = next.Value;
                continue;
            }
            // The name of a device says more than its address of today.
            if (_byFullName[name].Take(2).ToList() is [var device]) return [device.Id];
            return entries.Count > 0 ? entries.Select(Owner).OfType<Guid>().Distinct().ToList() : CalledLike(name) is { } called ? [called] : [];
        }
        return [];
    }

    /// <summary>
    /// The asset with the hostname of a name that no zone has an entry for. Active Directory hides what computers register from
    /// most accounts, and a Linux server often reports no domain: then its hostname is all there is. Only for names in a zone
    /// that was read: "mail" of another company is not the server called like it here.
    /// </summary>
    private Guid? CalledLike(string name)
    {
        var dot = name.IndexOf('.');
        if (dot < 0 || _zones.Contains(name) || !InZone(name[(dot + 1)..])) return null;
        var called = _byHostname[name[..dot]].ToList();
        // It is known who has exactly this name: a machine without an asset, or several.
        if (called.Any(m => m.FullNames.Contains(name))) return null;
        // One that reports a domain is in another one.
        return called.Where(m => m.IsAsset && m.FullNames.Count == 0).Take(2).ToList() is [var only] ? only.Id : null;
    }

    private bool InZone(string domain)
    {
        while (!_zones.Contains(domain))
        {
            var dot = domain.IndexOf('.');
            if (dot < 0) return false;
            domain = domain[(dot + 1)..];
        }
        return true;
    }

    /// <summary>
    /// What DNS knows about a name. Two companies can both have a zone "intern.local": the one the question comes from is asked
    /// first, and the others only for names it does not have.
    /// </summary>
    private List<DnsEntry> Find(string name, string integration)
    {
        var all = _entries[name].ToList();
        var own = all.Where(e => e.Integration == integration).ToList();
        return (own.Count > 0 ? own : all).Select(e => e.Entry).Distinct().ToList();
    }
}
