using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using TopFeed.Core.Dns;
using TopFeed.Sources.ActiveDirectory;
using TopFeed.Sources.Proxies;

namespace TopFeed.Sources.Tests;

/// <summary>The DNS zones in Active Directory, read from an LDAP server with several parts that hold zones.</summary>
public sealed class ActiveDirectoryDnsTests
{
    private const string Domain = "DC=corp,DC=example,DC=ch", InDomain = $"DC=DomainDnsZones,{Domain}", InForest = $"DC=ForestDnsZones,{Domain}", OfBranch = $"DC=BranchDns,{Domain}";

    // ---------- the bytes of an entry ----------

    private static byte[] Entry(ushort type, byte[] data, uint hours = 0, byte rank = 0xF0)
    {
        var b = new byte[24 + data.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(b, (ushort)data.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(2), type);
        b[4] = 5;
        b[5] = rank;
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(12), 3600);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(20), hours);
        data.CopyTo(b, 24);
        return b;
    }

    private static byte[] Address(string ip, uint hours = 0, byte rank = 0xF0)
    {
        var bytes = IPAddress.Parse(ip).GetAddressBytes();
        return Entry((ushort)(bytes.Length == 4 ? 1 : 28), bytes, hours, rank);
    }

    private static byte[] Alias(string target, ushort type = 5)
    {
        var labels = target.Split('.').SelectMany(l => (byte[])[(byte)Encoding.UTF8.GetByteCount(l), .. Encoding.UTF8.GetBytes(l)]).ToArray();
        return Entry(type, [(byte)(labels.Length + 1), (byte)target.Split('.').Length, .. labels, 0]);
    }

    [Fact]
    public void An_entry_is_read_as_it_is_stored()
    {
        // As a domain controller stores them: a static address, one a computer registered itself, and an alias.
        static byte[] Hex(string s) => Convert.FromHexString(s.Replace(" ", ""));
        Assert.Equal(new DnsEntry("n", DnsType.A, "10.10.1.15"), AdDns.Parse("n", Hex("0400 0100 05F0 0000 2A000000 00000E10 00000000 00000000 0A0A010F")));
        Assert.Equal(new DnsEntry("n", DnsType.A, "10.20.0.7", Dynamic: true), AdDns.Parse("n", Hex("0400 0100 05F0 0000 2A000000 000004B0 00000000 C0CB3800 0A140007")));
        Assert.Equal(new DnsEntry("n", DnsType.CNAME, "srv01.corp.example.ch"),
            AdDns.Parse("n", Hex("1900 0500 05F0 0000 2A000000 00000E10 00000000 00000000 1704 05 7372763031 04 636F7270 07 6578616D706C65 02 6368 00")));
        Assert.Equal(new DnsEntry("n", DnsType.AAAA, "2001:db8::5"), AdDns.Parse("n", Address("2001:DB8:0:0::5")));
    }

    [Fact]
    public void What_is_no_usable_entry_is_left_out()
    {
        Assert.Null(AdDns.Parse("n", []));
        Assert.Null(AdDns.Parse("n", new byte[23]));
        Assert.Null(AdDns.Parse("n", Address("10.0.0.1")[..^1])); // cut off
        Assert.Null(AdDns.Parse("n", Address("10.0.0.1", rank: 0x82))); // the address of another name server
        Assert.Null(AdDns.Parse("n", Address("127.0.0.1")));
        Assert.Null(AdDns.Parse("n", Alias("ns1.corp.example.ch", type: 2)));
        Assert.Null(AdDns.Parse("n", Entry(0, [1, 2, 3, 4, 5, 6, 7, 8]))); // deleted
        Assert.Null(AdDns.Parse("n", Entry(5, [20, 3, 5, 65, 66]))); // a name longer than the entry
        Assert.Null(AdDns.Parse("srv.example.ch", Alias("SRV.example.ch"))); // an alias of itself
    }

    // ---------- the directory ----------

    private static DirectoryObject Container(string dn) => new(dn, ("objectClass", "container"));
    private static DirectoryObject Zone(string name, string container, uint kind = 1)
    {
        var property = new byte[24];
        property[0] = 4;
        property[12] = 1;
        property[16] = 1;
        property[20] = (byte)kind;
        return new($"DC={name},{container}", ("objectClass", "dnsZone"), ("dc", name), ("dNSProperty", new byte[] { 1, 0, 0, 0 }), ("dNSProperty", property));
    }
    private static DirectoryObject Node(string name, DirectoryObject zone, params byte[][] entries) =>
        new($"DC={name},{zone.Dn}", [("objectClass", "dnsNode"), ("dc", name), .. entries.Select(e => ("dnsRecord", (object)e))]);

    private static List<DirectoryObject> Directory()
    {
        string domainZones = $"CN=MicrosoftDNS,{InDomain}", forestZones = $"CN=MicrosoftDNS,{InForest}", branchZones = $"CN=MicrosoftDNS,{OfBranch}", oldZones = $"CN=MicrosoftDNS,CN=System,{Domain}";
        DirectoryObject corp = Zone("corp.example.ch", domainZones), services = Zone("Example.ch", forestZones), plant = Zone("ot.example.ch", branchZones), old = Zone("old.example.ch", oldZones),
            reverse = Zone("1.10.10.in-addr.arpa", domainZones), locator = Zone("_msdcs.corp.example.ch", forestZones), partner = Zone("partner.example.com", forestZones, kind: 4), deleted = Zone("..Deleted-gone.example.ch", domainZones);
        return
        [
            new("", ("namingContexts", Domain), ("namingContexts", $"CN=Configuration,{Domain}"), ("namingContexts", $"CN=Schema,CN=Configuration,{Domain}"),
                ("namingContexts", InDomain), ("namingContexts", InForest), ("namingContexts", OfBranch)),
            Container(Domain), new($"CN=SRV01,{Domain}", ("objectCategory", "computer"), ("cn", "SRV01"), ("dNSHostName", "srv01.corp.example.ch"), ("objectGUID", Guid.NewGuid().ToByteArray())),
            Container(domainZones), Container(forestZones), Container(branchZones), Container(oldZones),
            corp, services, plant, old, reverse, locator, partner, deleted, Zone("RootDNSServers", oldZones),
            Node("@", corp, Address("10.10.0.10", hours: 3721000), Alias("dc01.corp.example.ch", type: 2)),
            Node("srv01", corp, Address("10.10.1.15", hours: 3721000)),
            Node("lx-db", corp, Address("10.10.1.20"), Address("2001:db8::20")),
            Node("app.test", corp, Address("10.10.1.21")), // a name with a dot is one object
            Node("files", corp, Alias("SRV01.corp.example.ch")),
            Node("_ldap._tcp", corp, Entry(33, new byte[12])),
            Node("_dmarc", corp, Alias("other.example.com")),
            Node("DomainDnsZones", corp, Address("10.10.0.10")),
            Node("twice\nCNF:5f0c", corp, Address("10.10.1.99")),
            new($"DC=gone,{corp.Dn}", ("objectClass", "dnsNode"), ("dc", "gone"), ("dNSTombstoned", "TRUE"), ("dnsRecord", Address("10.10.1.98"))),
            Node("@", services, Alias("dc01.corp.example.ch", type: 2)),
            Node("intranet", services, Alias("files.corp.example.ch")),
            Node("@", plant, Alias("dc01.corp.example.ch", type: 2)),
            Node("srv01", plant, Address("10.90.1.15")),
            Node("@", old, Alias("dc01.corp.example.ch", type: 2)),
            Node("@", reverse, Alias("dc01.corp.example.ch", type: 2)), Node("15", reverse, Alias("srv01.corp.example.ch", type: 12)),
            Node("@", locator, Alias("dc01.corp.example.ch", type: 2)), Node("9b1c", locator, Alias("dc01.corp.example.ch")),
        ];
    }

    private static IntegrationConfig Config(FakeDirectory directory, bool dns = true) => new()
    {
        Id = "ad", Type = IntegrationType.ActiveDirectory, Name = "AD",
        Settings = new Dictionary<string, string>
        {
            ["server"] = "127.0.0.1", ["security"] = "none", ["port"] = directory.Port.ToString(CultureInfo.InvariantCulture), ["baseDn"] = Domain, ["bindDn"] = "svc@corp.example.ch", ["readDns"] = dns ? "true" : "false",
        },
        Secrets = new Dictionary<string, string> { ["password"] = "test" },
    };

    private static ActiveDirectoryAdapter Adapter() => new(NullLogger<ActiveDirectoryAdapter>.Instance);

    [Fact]
    public async Task Every_zone_in_every_part_of_the_directory_is_read_with_its_addresses_and_aliases()
    {
        await using var directory = new FakeDirectory(Directory());
        var result = await Adapter().FetchAsync(Config(directory), TestContext.Current.CancellationToken);

        Assert.Single(result.Records);
        Assert.True(result.IsComplete);
        Assert.Empty(result.Warnings);
        Assert.True(result.Dns!.IsComplete);
        Assert.Equal(["corp.example.ch", "example.ch", "old.example.ch", "ot.example.ch"], result.Dns.Zones.Select(z => z.Name));
        Assert.Equal(
        [
            new("app.test.corp.example.ch", DnsType.A, "10.10.1.21"),
            new("corp.example.ch", DnsType.A, "10.10.0.10", Dynamic: true),
            new("files.corp.example.ch", DnsType.CNAME, "srv01.corp.example.ch"),
            new("lx-db.corp.example.ch", DnsType.A, "10.10.1.20"),
            new("lx-db.corp.example.ch", DnsType.AAAA, "2001:db8::20"),
            new("srv01.corp.example.ch", DnsType.A, "10.10.1.15", Dynamic: true),
        ], result.Dns.Zones[0].Entries);
        Assert.Equal([new("intranet.example.ch", DnsType.CNAME, "files.corp.example.ch")], result.Dns.Zones[1].Entries);
        Assert.Empty(result.Dns.Zones[2].Entries);
        Assert.Equal([new("srv01.ot.example.ch", DnsType.A, "10.90.1.15")], result.Dns.Zones[3].Entries);
    }

    [Fact]
    public async Task Entries_the_account_may_not_read_are_counted_and_the_others_still_read()
    {
        // By default that is so for what computers register themselves, in a domain where everything else can be read.
        static DirectoryObject Hide(DirectoryObject o) => o.Dn.StartsWith("DC=srv01,DC=corp.", StringComparison.Ordinal) || o.Dn.StartsWith("DC=_ldap._tcp,", StringComparison.Ordinal) ? o with { Hidden = true } : o;
        await using var directory = new FakeDirectory([.. Directory().Select(Hide)]);
        var result = await Adapter().FetchAsync(Config(directory), TestContext.Current.CancellationToken);
        Assert.Empty(result.Warnings);
        Assert.True(result.Dns!.IsComplete);
        var corp = result.Dns.Zones.Single(z => z.Name == "corp.example.ch");
        Assert.Contains(corp.Entries, e => e.Name == "files.corp.example.ch" && e.Value == "srv01.corp.example.ch");
        Assert.DoesNotContain(corp.Entries, e => e.Name is "srv01.corp.example.ch" or "gone.corp.example.ch");
        Assert.Equal(1, corp.Unreadable); // not the one for a service
        Assert.All(result.Dns.Zones.Where(z => z != corp), z => Assert.Equal(0, z.Unreadable));
    }

    [Fact]
    public async Task A_zone_with_nothing_but_unreadable_entries_is_a_warning()
    {
        await using var directory = new FakeDirectory([.. Directory().Select(o => o.Dn.Contains(",DC=ot.example.ch,") ? o with { Hidden = true } : o)]);
        var result = await Adapter().FetchAsync(Config(directory), TestContext.Current.CancellationToken);
        Assert.False(result.Dns!.IsComplete);
        Assert.DoesNotContain(result.Dns.Zones, z => z.Name == "ot.example.ch");
        Assert.Contains("ot.example.ch", Assert.Single(result.Warnings));
    }

    [Fact]
    public async Task Without_the_switch_no_zone_is_looked_for()
    {
        await using var directory = new FakeDirectory(Directory());
        Assert.Null((await Adapter().FetchAsync(Config(directory, dns: false), TestContext.Current.CancellationToken)).Dns);
        Assert.Equal([Domain], directory.Bases);
    }

    [Fact]
    public async Task A_zone_that_cannot_be_read_is_a_warning_and_the_computers_still_count()
    {
        // The account sees the zone of the plant but nothing in it.
        await using (var directory = new FakeDirectory([.. Directory().Where(o => !o.Dn.Contains(",DC=ot.example.ch,"))]))
        {
            var result = await Adapter().FetchAsync(Config(directory), TestContext.Current.CancellationToken);
            Assert.Single(result.Records);
            Assert.True(result.IsComplete);
            Assert.False(result.Dns!.IsComplete);
            Assert.Equal(["corp.example.ch", "example.ch", "old.example.ch"], result.Dns.Zones.Select(z => z.Name));
            Assert.Contains("ot.example.ch", Assert.Single(result.Warnings));
        }
        // The server stops answering in the middle.
        await using (var directory = new FakeDirectory(Directory()) { Broken = InForest })
        {
            var result = await Adapter().FetchAsync(Config(directory), TestContext.Current.CancellationToken);
            Assert.Single(result.Records);
            Assert.False(result.Dns!.IsComplete);
            Assert.Contains("is not available at the moment", Assert.Single(result.Warnings));
        }
        // A domain controller without DNS.
        await using (var directory = new FakeDirectory([.. Directory().Where(o => !o.Dn.Contains("CN=MicrosoftDNS"))]))
        {
            var result = await Adapter().FetchAsync(Config(directory), TestContext.Current.CancellationToken);
            Assert.Single(result.Records);
            Assert.Empty(result.Dns!.Zones);
            Assert.False(result.Dns.IsComplete);
            Assert.Contains("also a DNS server", Assert.Single(result.Warnings));
        }
    }

    [Fact]
    public async Task The_connection_test_names_the_zones()
    {
        await using (var directory = new FakeDirectory(Directory()))
        {
            var test = await Adapter().TestAsync(Config(directory), TestContext.Current.CancellationToken);
            Assert.True(test.Ok, test.Message);
            Assert.EndsWith("DNS zones: corp.example.ch, example.ch, old.example.ch, ot.example.ch.", test.Message);
            Assert.DoesNotContain("DNS", (await Adapter().TestAsync(Config(directory, dns: false), TestContext.Current.CancellationToken)).Message);
        }
        await using (var directory = new FakeDirectory([.. Directory().Where(o => !o.Dn.Contains("CN=MicrosoftDNS"))]))
        {
            var test = await Adapter().TestAsync(Config(directory), TestContext.Current.CancellationToken);
            Assert.False(test.Ok);
            Assert.Contains("no DNS names can be read", test.Message);
        }
    }

    // ---------- on the way from a proxy ----------

    [Fact]
    public void Zones_survive_the_way_from_a_proxy_also_in_pieces()
    {
        List<DnsZone> zones =
        [
            new("corp.example.ch", [.. Enumerable.Range(0, 2500).Select(n => new DnsEntry($"h{n}.corp.example.ch", DnsType.A, $"10.1.{n / 250}.{n % 250 + 1}", Dynamic: n % 2 == 0))]),
            new("empty.example.ch", []) { Unreadable = 3 }, new("example.ch", [new("www.example.ch", DnsType.CNAME, "h1.corp.example.ch")]),
        ];
        zones[0] = zones[0] with { Unreadable = 40 };
        var parts = ProxyRecords.PackZones(zones, partSize: 50_000);
        Assert.True(parts.Count > 1);
        var arrived = DnsZone.Merge(parts.SelectMany(p => ProxyRecords.UnpackZones(p)));
        Assert.Equal(zones.Select(z => z.Name), arrived.Select(z => z.Name));
        for (var i = 0; i < zones.Count; i++) Assert.Equal(zones[i].Entries, arrived[i].Entries);
        Assert.Equal([40, 3, 0], arrived.Select(z => z.Unreadable));
    }

    [Fact]
    public void Entries_from_a_proxy_that_cannot_be_used_are_left_out()
    {
        var parts = ProxyRecords.PackZones([new("example.ch", [new("a.example.ch", DnsType.A, "not an address"), new("", DnsType.A, "10.0.0.1"), new("b.example.ch", DnsType.A, "10.0.0.2"), new(new('x', 300), DnsType.CNAME, "b.example.ch")])]);
        Assert.Equal(["b.example.ch"], ProxyRecords.UnpackZones(parts[0]).Single().Entries.Select(e => e.Name));
        Assert.Throws<InvalidDataException>(() => ProxyRecords.UnpackZones(ProxyRecords.PackZones([new("", [])])[0]));
        Assert.Throws<InvalidDataException>(() => ProxyRecords.UnpackZones(new byte[] { 1, 2, 3 }));
    }
}
