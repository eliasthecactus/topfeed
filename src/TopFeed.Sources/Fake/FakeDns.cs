using TopFeed.Core.Dns;

namespace TopFeed.Sources.Fake;

/// <summary>
/// The DNS zones of the fake Active Directory: the one of the domain with what the devices register themselves, one for the
/// names of services, and one of another network with a host that is called like a server here.
/// </summary>
public static class FakeDns
{
    public static IReadOnlyList<DnsZone> Zones(FakeFleet fleet)
    {
        const string domain = "corp.example.ch", services = "example.ch", plant = "ot.example.ch";
        var servers = fleet.Devices.Where(d => d.Kind == FakeKind.VirtualServer && d.InVCenter && d.Ip is not null).ToList();
        var windows = servers.Where(d => d.InAd).ToList();
        var linux = servers.Where(d => !d.InAd).ToList();
        if (windows.Count < 3 || linux.Count < 2) return [];
        DnsEntry Host(FakeDevice d, bool dynamic) => new($"{d.Hostname}.{domain}", DnsType.A, d.Ip!, dynamic);
        return
        [
            new(domain,
            [
                .. fleet.Devices.Where(d => d.InAd && d.Ip is not null && d.DaysSinceSeen < 30).Select(d => Host(d, dynamic: true)),
                // Nobody registers a Linux server, so an admin entered them.
                .. linux.Select(d => Host(d, dynamic: false)),
                new($"print01.{domain}", DnsType.A, "10.20.0.12"), // a notebook has the address, and does not become the printer
                new($"old-app.{domain}", DnsType.A, "10.10.1.250"), // nobody has the address any more
                new($"files.{domain}", DnsType.CNAME, $"{windows[1].Hostname}.{domain}"),
                new($"wiki.{domain}", DnsType.CNAME, $"{linux[0].Hostname}.{domain}"),
            ]),
            new(services,
            [
                new($"portal.{services}", DnsType.A, windows[0].Ip!),
                new($"intranet.{services}", DnsType.CNAME, $"portal.{services}"),
                new($"docs.{services}", DnsType.CNAME, $"wiki.{domain}"),
            ]),
            new(plant, [new($"{windows[2].Hostname}.{plant}", DnsType.A, "10.91.0.20"), new($"historian.{plant}", DnsType.CNAME, $"{windows[2].Hostname}.{plant}")]),
        ];
    }
}
