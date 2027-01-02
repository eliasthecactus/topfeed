using TopFeed.Core.Dns;

namespace TopFeed.Core.Tests;

/// <summary>Which device a name in DNS belongs to.</summary>
public class DnsAssignmentTests
{
    private static readonly DateTimeOffset Now = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static DnsEntry A(string name, string ip, bool dynamic = false) => new(name, ip.Contains(':') ? DnsType.AAAA : DnsType.A, ip, dynamic);
    private static DnsEntry Alias(string name, string target) => new(name, DnsType.CNAME, target);
    private static SourceZone Zone(string name, params DnsEntry[] entries) => new("ad", new(name, entries));

    /// <summary>A server with an address seen so many days ago.</summary>
    private static DnsMachine Server(string fullName, string ip, int days = 0, bool asset = true, bool steady = true) =>
        new(Guid.NewGuid(), asset, fullName.Split('.')[0], fullName.Contains('.') ? [fullName] : [], [new(ip, Now.AddDays(-days), steady)]);
    private static DnsMachine Notebook(string fullName, string ip, int days = 0) => Server(fullName, ip, days, steady: false);

    private static List<string> NamesOf(DnsMachine m, IReadOnlyList<SourceZone> zones, params DnsMachine[] others) =>
        (DnsAssignment.Assign(zones, [m, .. others]).GetValueOrDefault(m.Id) ?? []).Select(n => n.Name).ToList();

    [Fact]
    public void A_static_entry_belongs_to_the_device_with_its_address_and_an_alias_to_the_end_of_the_line()
    {
        var server = Server("srv01.corp.example.ch", "10.10.1.15");
        SourceZone[] zones =
        [
            Zone("corp.example.ch", A("srv01.corp.example.ch", "10.10.1.15", dynamic: true), A("erp.corp.example.ch", "10.10.1.15"), A("gone.corp.example.ch", "10.10.1.99"), Alias("files.corp.example.ch", "srv01.corp.example.ch")),
            Zone("example.ch", Alias("intranet.example.ch", "files.corp.example.ch"), Alias("www.example.ch", "host.elsewhere.example.com")),
        ];
        Assert.Equal(
        [
            new("erp.corp.example.ch", DnsType.A, "10.10.1.15", "corp.example.ch", "ad"),
            new("files.corp.example.ch", DnsType.CNAME, "srv01.corp.example.ch", "corp.example.ch", "ad"),
            new DeviceDnsName("intranet.example.ch", DnsType.CNAME, "files.corp.example.ch", "example.ch", "ad"),
        ], Assert.Single(DnsAssignment.Assign(zones, [server])).Value);
    }

    [Fact]
    public void The_same_host_name_in_two_zones_is_two_machines()
    {
        SourceZone[] zones =
        [
            Zone("corp.example.ch", A("srv01.corp.example.ch", "10.10.1.15"), Alias("app.corp.example.ch", "srv01.corp.example.ch")),
            Zone("ot.example.ch", A("srv01.ot.example.ch", "10.90.1.15"), Alias("historian.ot.example.ch", "srv01.ot.example.ch")),
        ];
        DnsMachine office = Server("srv01.corp.example.ch", "10.10.1.15"), plant = Server("srv01.ot.example.ch", "10.90.1.15");
        Assert.Equal(["app.corp.example.ch", "srv01.corp.example.ch"], NamesOf(office, zones, plant));
        Assert.Equal(["historian.ot.example.ch", "srv01.ot.example.ch"], NamesOf(plant, zones, office));
        // Only one of them is known: it does not get the names of the other one because it is called the same.
        Assert.Equal(["app.corp.example.ch", "srv01.corp.example.ch"], NamesOf(office, zones));
    }

    [Fact]
    public void An_alias_leads_into_the_zone_of_another_integration()
    {
        var server = Server("srv01", "10.10.1.15");
        SourceZone[] zones = [Zone("corp.example.ch", A("srv01.corp.example.ch", "10.10.1.15", dynamic: true)), new("ad-dmz", new("dmz.example.ch", [Alias("shop.dmz.example.ch", "srv01.corp.example.ch")]))];
        var name = Assert.Single(Assert.Single(DnsAssignment.Assign(zones, [server])).Value);
        Assert.Equal(("shop.dmz.example.ch", "dmz.example.ch", "ad-dmz"), (name.Name, name.Zone, name.Integration));
    }

    [Fact]
    public void Two_companies_with_a_zone_of_the_same_name_do_not_mix()
    {
        DnsMachine first = Server("web.intern.local", "10.1.0.5") with { FullNames = [] }, second = Server("web.intern.local", "10.2.0.5") with { FullNames = [] };
        SourceZone[] zones =
        [
            new("a", new("intern.local", [A("web.intern.local", "10.1.0.5"), Alias("shop.intern.local", "web.intern.local")])),
            new("b", new("intern.local", [A("web.intern.local", "10.2.0.5"), Alias("desk.intern.local", "web.intern.local")])),
        ];
        Assert.Equal(["shop.intern.local", "web.intern.local"], NamesOf(first, zones, second));
        Assert.Equal(["desk.intern.local", "web.intern.local"], NamesOf(second, zones, first));
    }

    [Fact]
    public void The_same_zone_from_two_domain_controllers_counts_once()
    {
        var server = Server("srv01.corp.example.ch", "10.10.1.15");
        var zone = new DnsZone("corp.example.ch", [A("erp.corp.example.ch", "10.10.1.15"), Alias("files.corp.example.ch", "srv01.corp.example.ch")]);
        Assert.Equal(["erp.corp.example.ch", "files.corp.example.ch"], NamesOf(server, [new("dc1", zone), new("dc2", zone)]));
    }

    [Fact]
    public void An_address_of_two_machines_says_nothing_unless_the_entry_has_the_name_of_one()
    {
        DnsMachine one = Server("srv01", "10.10.1.15"), two = Server("srv02", "10.10.1.15");
        SourceZone[] zones = [Zone("corp.example.ch", A("erp.corp.example.ch", "10.10.1.15"), A("srv02.corp.example.ch", "10.10.1.15"))];
        Assert.Empty(NamesOf(one, zones, two));
        Assert.Equal(["srv02.corp.example.ch"], NamesOf(two, zones, one));
        // Also a machine that is not in TOPdesk has its address.
        Assert.Empty(NamesOf(one, zones, two with { IsAsset = false }));
        // But not a record of the same machine that is not linked yet.
        Assert.Equal(["erp.corp.example.ch", "srv02.corp.example.ch"], NamesOf(one, zones, Server("srv01", "10.10.1.15", asset: false)));
    }

    [Fact]
    public void An_address_that_moved_belongs_to_the_new_machine()
    {
        DnsMachine old = Server("srv-old", "10.10.1.15", days: 30), now = Server("srv-new", "10.10.1.15");
        SourceZone[] zones = [Zone("corp.example.ch", A("erp.corp.example.ch", "10.10.1.15"), A("srv-old.corp.example.ch", "10.10.1.15"))];
        Assert.Equal(["erp.corp.example.ch", "srv-old.corp.example.ch"], NamesOf(now, zones, old));
        Assert.Empty(NamesOf(old, zones, now));
        // Nobody else has it: a server that is off keeps its names.
        Assert.Equal(["erp.corp.example.ch", "srv-old.corp.example.ch"], NamesOf(old, zones));
    }

    [Fact]
    public void A_notebook_does_not_become_the_printer_whose_address_it_has_at_home()
    {
        var notebook = Notebook("nb-1001.corp.example.ch", "192.168.1.20");
        SourceZone[] zones = [Zone("corp.example.ch", A("print01.corp.example.ch", "192.168.1.20"), A("nb-1001.corp.example.ch", "192.168.1.20"), Alias("lab.corp.example.ch", "nb-1001.corp.example.ch"))];
        // What is about the notebook itself counts.
        Assert.Equal(["lab.corp.example.ch", "nb-1001.corp.example.ch"], NamesOf(notebook, zones));
        // And it takes no name away from the server that has the address, even one that was seen earlier.
        Assert.Equal(["print01.corp.example.ch"], NamesOf(Server("print01", "192.168.1.20", days: 10), zones, notebook));
    }

    [Fact]
    public void Aliases_that_run_in_a_circle_or_into_nothing_belong_to_nobody()
    {
        var server = Server("srv01.corp.example.ch", "10.10.1.15");
        SourceZone[] zones = [Zone("corp.example.ch", [Alias("a.corp.example.ch", "b.corp.example.ch"), Alias("b.corp.example.ch", "c.corp.example.ch"), Alias("c.corp.example.ch", "a.corp.example.ch"),
            Alias("lost.corp.example.ch", "nothing.corp.example.ch"), .. Enumerable.Range(0, 20).Select(n => Alias($"n{n}.corp.example.ch", n == 19 ? "srv01.corp.example.ch" : $"n{n + 1}.corp.example.ch"))])];
        Assert.Equal(10, NamesOf(server, zones).Count);
    }

    [Fact]
    public void An_alias_of_a_name_whose_entry_is_unknown_belongs_to_the_device_called_like_it()
    {
        // An account of Active Directory often cannot read what computers register, and a Linux server reports no domain.
        var server = Server("srv01", "10.10.1.15");
        SourceZone[] zones =
        [
            Zone("corp.example.ch", Alias("files.corp.example.ch", "srv01.corp.example.ch"), Alias("self.corp.example.ch", "corp.example.ch")),
            Zone("example.ch", Alias("intranet.example.ch", "files.corp.example.ch"), Alias("www.example.ch", "srv01.elsewhere.example.com")),
        ];
        Assert.Equal(["files.corp.example.ch", "intranet.example.ch"], NamesOf(server, zones));
        // One that reports another domain is another machine. Its namesake without a domain is left.
        var plant = Server("srv01.ot.example.net", "10.90.1.15");
        Assert.Empty(NamesOf(plant, zones));
        Assert.Equal(["files.corp.example.ch", "intranet.example.ch"], NamesOf(server, zones, plant));
        // Two that could be meant, or one that is meant and has no asset.
        Assert.Empty(NamesOf(server, zones, Server("srv01", "10.10.1.16")));
        Assert.Empty(NamesOf(server, zones, Server("srv01.corp.example.ch", "10.10.1.16", asset: false)));
        // A record of the same machine that is not linked yet is no second one.
        Assert.Equal(2, NamesOf(server, zones, Server("srv01", "10.10.1.15", asset: false)).Count);
        // The name of a domain is no machine.
        Assert.Empty(NamesOf(Server("corp", "10.10.1.17"), zones));
    }

    [Fact]
    public void An_entry_that_can_be_read_says_more_than_the_hostname()
    {
        var server = Server("srv01", "10.10.1.15");
        Assert.Empty(NamesOf(server, [Zone("corp.example.ch", A("srv01.corp.example.ch", "10.10.9.9"), Alias("files.corp.example.ch", "srv01.corp.example.ch"))]));
    }

    [Fact]
    public void An_alias_of_a_name_with_two_addresses_belongs_to_both_machines()
    {
        DnsMachine one = Server("web1", "10.10.1.1"), two = Server("web2", "2001:db8::2");
        SourceZone[] zones = [Zone("example.ch", A("farm.example.ch", "10.10.1.1"), A("farm.example.ch", "2001:db8::2"), Alias("www.example.ch", "farm.example.ch"))];
        Assert.Equal(["farm.example.ch", "www.example.ch"], NamesOf(one, zones, two));
        Assert.Equal(["farm.example.ch", "www.example.ch"], NamesOf(two, zones, one));
    }

    [Theory]
    [InlineData("10.0.0.5/24", "10.0.0.5")]
    [InlineData(" 10.0.0.5 ", "10.0.0.5")]
    [InlineData("2001:DB8:0:0::5%12", "2001:db8::5")]
    [InlineData("::ffff:10.0.0.5", "10.0.0.5")]
    [InlineData("127.0.0.1", null)]
    [InlineData("169.254.10.1", null)]
    [InlineData("fe80::1%4", null)]
    [InlineData("0.0.0.0", null)]
    [InlineData("srv01", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void An_address_has_one_form(string? text, string? expected) => Assert.Equal(expected, DnsAddress.Normalize(text));

    [Fact]
    public void The_value_for_a_field_has_each_name_once_and_is_cut_between_two()
    {
        List<DeviceDnsName> names = [new("b.example.ch", DnsType.A, "10.0.0.1", "example.ch", "ad"), new("a.example.ch", DnsType.AAAA, "2001:db8::1", "example.ch", "ad"), new("a.example.ch", DnsType.A, "10.0.0.1", "example.ch", "ad")];
        Assert.Equal("a.example.ch, b.example.ch", DeviceDnsName.Text(names, aliases: false));
        Assert.Null(DeviceDnsName.Text(names, aliases: true));
        var many = DeviceDnsName.Text(Enumerable.Range(100, 200).Select(n => new DeviceDnsName($"www{n}.example.ch", DnsType.CNAME, "a.example.ch", "example.ch", "ad")), aliases: true)!;
        Assert.True(many.Length <= DeviceDnsName.MaxText);
        Assert.EndsWith(".example.ch, ...", many);
    }
}
