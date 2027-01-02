using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TopFeed.Core.Dns;
using TopFeed.Core.Merging;
using TopFeed.Core.Model;
using TopFeed.Core.Reconciliation;
using TopFeed.Host.Card;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Search;
using TopFeed.Infrastructure.Sync;
using TopFeed.Infrastructure.Topdesk;
using TopFeed.Sources.Fake;

namespace TopFeed.Integration.Tests;

/// <summary>DNS names in the whole pipeline: the demo data has three zones in the fake Active Directory.</summary>
[Collection("pipeline")]
public sealed class DnsNamesTests
{
    private const string Domain = "corp.example.ch", Services = "example.ch", Plant = "ot.example.ch", NamesField = "dns_names", AliasesField = "dns_aliases";

    private static Task SetAsync(Pipeline p, bool dns, bool dryRun = false, bool enabled = true) => p.Services.GetRequiredService<IntegrationStore>().SaveAsync(
        new IntegrationEntity { Id = "ad", Type = nameof(IntegrationType.ActiveDirectory), Name = "ad", Enabled = enabled, DryRun = dryRun, UseFake = true, IntervalMinutes = 60, SettingsJson = dns ? """{"readDns":"true"}""" : "{}" },
        new Dictionary<string, string>(), "test");

    private static async Task MapAsync(Pipeline p)
    {
        var settings = p.Services.GetRequiredService<SettingsStore>();
        var mapping = await settings.MappingAsync();
        await settings.SetAsync(SettingKeys.TopdeskMapping, mapping with
        {
            HardwareTemplates = mapping.HardwareTemplates.Select(t => t with { Fields = [.. t.Fields, new(FieldKeys.DnsNames, NamesField), new(FieldKeys.DnsAliases, AliasesField)] }).ToList(),
        }, "test");
    }

    private static List<DeviceDnsName> NamesOf(DeviceEntity d) => d.DnsNamesJson is null ? [] : Json.Read<List<DeviceDnsName>>(d.DnsNamesJson);
    private static string? Merged(DeviceEntity d, string key) => Json.Read<Dictionary<string, MergedField>>(d.MergedJson).GetValueOrDefault(key)?.Value;

    /// <summary>The asset of the server an alias of the demo data leads to, and the name it points to.</summary>
    private static async Task<(DeviceEntity Device, string Host)> ServerOfAsync(Pipeline p, string alias)
    {
        var target = FakeDns.Zones(FakeFleet.Default).SelectMany(z => z.Entries).Single(e => e.Name == alias).Value;
        var host = target.Split('.')[0];
        var id = await p.QueryAsync(db => db.SourceRecords.Where(r => r.Hostname != null && r.Hostname.ToLower() == host && r.DeviceId != null && !r.IsDeleted).Select(r => r.DeviceId!.Value).Distinct().SingleAsync());
        return (await p.QueryAsync(db => db.Devices.AsNoTracking().SingleAsync(d => d.Id == id)), target);
    }

    private static List<FakeTopdeskWrite> Writes(Pipeline p) => p.Topdesk.Writes.Where(w => w.Payload.ContainsKey(NamesField) || w.Payload.ContainsKey(AliasesField)).ToList();

    [Fact]
    public async Task Names_from_every_zone_reach_the_device_its_card_the_search_and_TOPdesk()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await MapAsync(p);
        await SetAsync(p, dns: true);
        var run = await p.RunAsync();
        Assert.Contains("ad: 3 DNS zone(s) with ", run.Summary);
        Assert.Contains("DNS names: ", run.Summary);
        Assert.Equal([Domain, Services, Plant], await p.QueryAsync(db => db.DnsZones.Select(z => z.Zone).OrderBy(z => z).ToListAsync()));

        // An alias of an alias in another zone, and the static entry of the server itself.
        var (linux, host) = await ServerOfAsync(p, $"wiki.{Domain}");
        Assert.Equal(
        [
            new DeviceDnsName(host, DnsType.A, NamesOf(linux).Single(n => n.Type == DnsType.A).PointsTo, Domain, "ad"),
            new($"docs.{Services}", DnsType.CNAME, $"wiki.{Domain}", Services, "ad"),
            new($"wiki.{Domain}", DnsType.CNAME, host, Domain, "ad"),
        ], NamesOf(linux).OrderBy(n => n.Type).ThenBy(n => n.Name, StringComparer.Ordinal));
        // An alias of a name the server registered itself: that name is no news, the alias is.
        var (files, filesHost) = await ServerOfAsync(p, $"files.{Domain}");
        Assert.Equal([new DeviceDnsName($"files.{Domain}", DnsType.CNAME, filesHost, Domain, "ad")], NamesOf(files));
        Assert.Equal(($"files.{Domain}", null), (Merged(files, FieldKeys.DnsAliases), Merged(files, FieldKeys.DnsNames)));

        // The notebook is no printer, and the server is not the one of the plant that is called like it.
        var all = await p.QueryAsync(db => db.Devices.AsNoTracking().Where(d => d.DnsNamesJson != null).ToListAsync());
        Assert.DoesNotContain(all.SelectMany(NamesOf), n => n.Name.StartsWith("print01.", StringComparison.Ordinal) || n.Name.StartsWith("old-app.", StringComparison.Ordinal) || n.Zone == Plant);
        Assert.Contains(all.SelectMany(NamesOf), n => n.Name == $"intranet.{Services}");

        // TOPdesk
        var written = Assert.Single(Writes(p), w => w.Target == linux.TopdeskAssetId).Payload;
        Assert.Equal((host, $"docs.{Services}, wiki.{Domain}"), (written[NamesField], written[AliasesField]));

        // The card, those with an address first
        var cards = new AssetCardService(p.DbFactory, p.Services.GetRequiredService<IntegrationStore>(), p.Services.GetRequiredService<SettingsStore>());
        var card = (DeviceAssetCard)(await cards.LoadAsync(linux.TopdeskAssetId!, false, default))!;
        Assert.Equal((3, host), (card.DnsNameCount, card.DnsNames[0].Name));
        Assert.Contains(($"docs.{Services}", $"wiki.{Domain}"), card.DnsNames);

        // The search
        var mapping = await p.Services.GetRequiredService<SettingsStore>().MappingAsync();
        await using (var db = await p.DbFactory.CreateDbContextAsync())
        {
            foreach (var query in new[] { $"docs.{Services}", "docs.exam", $"WIKI.{Domain}" })
            {
                var hit = Assert.Single((await InventorySearch.DevicesAsync(db, SearchWord.Parse(query), mapping, 50, null)).Items);
                Assert.Equal((linux.Id, FoundIn.Dns), (hit.Id, Assert.Single(hit.Matches).In));
            }
            Assert.Empty((await InventorySearch.DevicesAsync(db, SearchWord.Parse($"docs.{Services}"), mapping, 50, [FoundIn.Name, FoundIn.Ip])).Items);
        }

        // Nothing moved: nothing changes and nothing is written again.
        var before = Writes(p).Count;
        run = await p.RunAsync();
        Assert.Contains("changed on 0", run.Summary);
        Assert.Equal(before, Writes(p).Count);
    }

    [Fact]
    public async Task Without_the_switch_nothing_is_read_and_switching_it_off_takes_the_names_away()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var run = await p.RunAsync();
        Assert.DoesNotContain("DNS", run.Summary);
        Assert.False(await p.QueryAsync(db => db.DnsZones.AnyAsync()) || await p.QueryAsync(db => db.Devices.AnyAsync(d => d.DnsNamesJson != null)));

        await SetAsync(p, dns: true);
        await p.RunAsync();
        Assert.True(await p.QueryAsync(db => db.Devices.AnyAsync(d => d.DnsNamesJson != null)));
        // An integration that is only switched off for a while keeps what it read, like its records.
        await SetAsync(p, dns: true, enabled: false);
        await p.RunAsync();
        Assert.Equal(3, await p.QueryAsync(db => db.DnsZones.CountAsync()));
        Assert.True(await p.QueryAsync(db => db.Devices.AnyAsync(d => d.DnsNamesJson != null)));

        await SetAsync(p, dns: false);
        await p.RunAsync();
        Assert.False(await p.QueryAsync(db => db.DnsZones.AnyAsync()) || await p.QueryAsync(db => db.Devices.AnyAsync(d => d.DnsNamesJson != null)));
        Assert.All(await p.QueryAsync(db => db.Devices.AsNoTracking().ToListAsync()), d => Assert.Null(Merged(d, FieldKeys.DnsAliases)));

        await SetAsync(p, dns: true);
        await p.RunAsync();
        await p.Services.GetRequiredService<IntegrationStore>().DeleteAsync("ad", "test");
        Assert.False(await p.QueryAsync(db => db.DnsZones.AnyAsync()));
        await p.RunAsync();
        Assert.False(await p.QueryAsync(db => db.Devices.AnyAsync(d => d.DnsNamesJson != null)));
    }

    [Fact]
    public async Task A_name_that_is_gone_is_emptied_in_TOPdesk_but_not_what_a_person_wrote()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await MapAsync(p);
        await SetAsync(p, dns: true);
        await p.RunAsync();
        var (files, _) = await ServerOfAsync(p, $"files.{Domain}");
        var (linux, host) = await ServerOfAsync(p, $"wiki.{Domain}");
        await p.Topdesk.UpdateAssetAsync(linux.TopdeskAssetId!, new Dictionary<string, string?> { [AliasesField] = "by hand" }, default);
        await p.RunAsync();

        // The entries are gone from DNS: taken out of the stored zones, while nothing is read that brings them back.
        await SetAsync(p, dns: true, enabled: false);
        await p.QueryAsync(async db =>
        {
            foreach (var z in await db.DnsZones.ToListAsync()) z.EntriesJson = Json.Write(Json.Read<List<DnsEntry>>(z.EntriesJson).Where(e => e.Type != DnsType.CNAME).ToList());
            return await db.SaveChangesAsync();
        });
        var before = Writes(p).Count;
        await p.RunAsync();
        var emptied = Assert.Single(Writes(p).Skip(before), w => w.Target == files.TopdeskAssetId).Payload;
        Assert.Equal([AliasesField], emptied.Keys);
        Assert.Null(emptied[AliasesField]);
        Assert.DoesNotContain(Writes(p).Skip(before), w => w.Target == linux.TopdeskAssetId);
        Assert.Equal("by hand", (await p.Topdesk.GetAssetAsync(linux.TopdeskAssetId!, default))!.Fields[AliasesField]);
        Assert.Equal(host, (await p.Topdesk.GetAssetAsync(linux.TopdeskAssetId!, default))!.Fields[NamesField]);

        before = Writes(p).Count;
        await p.QueryAsync(db => db.Devices.ExecuteUpdateAsync(s => s.SetProperty(d => d.Dirty, true)));
        await p.RunAsync();
        Assert.Equal(before, Writes(p).Count);

        // It is back.
        await SetAsync(p, dns: true);
        await p.RunAsync();
        Assert.Equal($"files.{Domain}", Assert.Single(Writes(p).Skip(before), w => w.Target == files.TopdeskAssetId).Payload[AliasesField]);
    }

    [Fact]
    public async Task While_only_the_integration_with_DNS_is_in_dry_run_only_the_names_wait()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await MapAsync(p);
        await SetAsync(p, dns: true, dryRun: true);
        await p.RunAsync();
        Assert.Empty(Writes(p));
        var (linux, host) = await ServerOfAsync(p, $"wiki.{Domain}");
        var waiting = Assert.Single(await p.QueryAsync(db => db.PendingChanges.AsNoTracking().Where(c => c.DeviceId == linux.Id && c.After!.Contains(NamesField)).ToListAsync()));
        Assert.Equal($"dns:{linux.Id}", waiting.Key);
        Assert.Contains(host, waiting.After);
        // A Linux server is not in Active Directory, so everything else about it is written.
        Assert.Contains(p.Topdesk.Writes, w => w.Target == linux.TopdeskAssetId && w.Payload.ContainsKey("os"));

        await SetAsync(p, dns: true);
        await p.QueryAsync(db => db.Devices.ExecuteUpdateAsync(s => s.SetProperty(d => d.Dirty, true)));
        await p.RunAsync();
        Assert.Equal(host, Assert.Single(Writes(p), w => w.Target == linux.TopdeskAssetId).Payload[NamesField]);
        Assert.False(await p.QueryAsync(db => db.PendingChanges.AnyAsync(c => c.Key == $"dns:{linux.Id}")));
    }

    [Fact]
    public async Task An_alias_finds_a_Linux_server_whose_own_entry_the_account_cannot_read()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        await using var db = await p.DbFactory.CreateDbContextAsync();
        var server = FakeFleet.Default.Devices.First(d => d.Kind == FakeKind.VirtualServer && d.InVCenter && d.Ip is not null && !d.InAd);
        var id = await db.SourceRecords.Where(r => r.Hostname != null && r.Hostname.ToLower() == server.Hostname.ToLower() && r.DeviceId != null && !r.IsDeleted).Select(r => r.DeviceId!.Value).Distinct().SingleAsync();
        // As its sources report it: with its hostname only, or with the domain Linux has before it gets one.
        async Task ReportAsync(string hostname)
        {
            foreach (var r in await db.SourceRecords.Where(r => r.DeviceId == id).ToListAsync())
            {
                var record = Json.Read<SourceRecord>(r.NormalizedJson);
                r.NormalizedJson = Json.Write(record with
                {
                    Ids = record.Ids with { Hostname = hostname }, Fields = record.Fields.Where(f => f.Key is not (FieldKeys.Domain or FieldKeys.Hostname)).ToDictionary(f => f.Key, f => f.Value),
                });
            }
            await db.SaveChangesAsync();
        }
        var host = server.Hostname.ToLowerInvariant();
        await DnsNames.StoreAsync(db, "ad", new([new(Domain, []) { Unreadable = 900 }, new(Services, [new($"topics.{Services}", DnsType.CNAME, $"{host}.{Domain}")])], IsComplete: true), DateTimeOffset.UtcNow, default);
        async Task<List<DeviceDnsName>> NamesAsync()
        {
            await DnsNames.AssignAsync(db, ["ad"], [], default);
            return NamesOf(await db.Devices.AsNoTracking().SingleAsync(d => d.Id == id));
        }
        foreach (var hostname in new[] { server.Hostname, $"{host}.localdomain" })
        {
            await ReportAsync($"{host}.elsewhere.example.net");
            Assert.Empty(await NamesAsync());
            await ReportAsync(hostname);
            Assert.Equal([new DeviceDnsName($"topics.{Services}", DnsType.CNAME, $"{host}.{Domain}", Services, "ad")], await NamesAsync());
        }
    }

    [Fact]
    public async Task A_zone_that_could_not_be_read_is_kept_and_zones_of_two_integrations_work_together()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        await using var db = await p.DbFactory.CreateDbContextAsync();
        var now = DateTimeOffset.UtcNow;
        var server = FakeFleet.Default.Devices.First(d => d.Kind == FakeKind.VirtualServer && d.InVCenter && d.Ip is not null && d.InAd);
        DnsZone first = new("a.example.ch", [new("srv.a.example.ch", DnsType.A, server.Ip!)]), second = new("b.example.ch", [new("www.b.example.ch", DnsType.CNAME, "srv.a.example.ch")]);
        await DnsNames.StoreAsync(db, "ad", new([first, new("c.example.ch", [])], IsComplete: true), now, default);
        await DnsNames.StoreAsync(db, "ad-2", new([second], IsComplete: true), now, default);
        Task<List<string>> Zones() => db.DnsZones.AsNoTracking().OrderBy(z => z.Zone).Select(z => z.IntegrationId + " " + z.Zone).ToListAsync();

        var result = await DnsNames.AssignAsync(db, ["ad", "ad-2"], [], default);
        Assert.Equal((2, 1, 1), (result.Names, result.Devices, result.Changed));
        Assert.Equal(0, (await DnsNames.AssignAsync(db, ["ad", "ad-2"], [], default)).Changed);
        // An address in a range that says nothing about a machine gives no name.
        Assert.Equal((0, 1), await IgnoringAsync(server.Ip! + "/32"));
        Assert.Equal((2, 1), await IgnoringAsync("192.0.2.0/24"));

        await DnsNames.StoreAsync(db, "ad", new([new("c.example.ch", [])], IsComplete: false), now, default);
        Assert.Equal(["ad a.example.ch", "ad-2 b.example.ch", "ad c.example.ch"], await Zones());
        await DnsNames.StoreAsync(db, "ad", new([first], IsComplete: true), now, default);
        Assert.Equal(["ad a.example.ch", "ad-2 b.example.ch"], await Zones());
        // The second one does not read DNS any more.
        Assert.Equal(1, (await DnsNames.AssignAsync(db, ["ad"], [], default)).Names);
        Assert.Equal(["ad a.example.ch"], await Zones());

        // An archived asset has no address of today.
        await db.Devices.Where(d => d.DnsNamesJson != null).ExecuteUpdateAsync(s => s.SetProperty(d => d.TopdeskArchived, true));
        Assert.Equal(0, (await DnsNames.AssignAsync(db, ["ad"], [], default)).Names);

        async Task<(int, int)> IgnoringAsync(string range)
        {
            var r = await DnsNames.AssignAsync(db, ["ad", "ad-2"], [range], default);
            return (r.Names, r.Changed);
        }
    }
}
