using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Search;
using TopFeed.Infrastructure.Sync;

namespace TopFeed.Integration.Tests;

/// <summary>The search behind the search box, the Devices page and AI assistants.</summary>
[Collection("pipeline")]
public sealed class InventorySearchTests
{
    [Theory]
    [InlineData("10.1.2.3", true, null)]
    [InlineData("10.1.", true, null)]
    [InlineData("10.", true, null)]
    [InlineData("10.1.2.3.4", false, null)]
    [InlineData("1013", false, null)]
    [InlineData("fe80::1", true, null)]
    [InlineData("AA:BB:CC", true, "aabbcc")]
    [InlineData("aa-bb-cc-dd-ee-ff", false, "aabbccddeeff")]
    [InlineData("aabb.ccdd.eeff", false, "aabbccddeeff")]
    [InlineData("AABBCCDDEEF0", false, "aabbccddeef0")]
    [InlineData("facade", false, null)]
    [InlineData("NB-1013", false, null)]
    public void A_word_can_be_an_address(string word, bool ip, string? mac)
    {
        var w = Assert.Single(SearchWord.Parse(word));
        Assert.Equal((ip, mac), (w.IsIp, w.Mac));
    }

    [Fact]
    public void What_was_typed_becomes_words_the_database_can_take()
    {
        Assert.Empty(SearchWord.Parse(null));
        Assert.Empty(SearchWord.Parse("  "));
        Assert.Empty(SearchWord.Parse(" a "));
        Assert.Equal(["anna", "muster"], SearchWord.Parse(" anna\t muster  ANNA ").Select(w => w.Text));
        Assert.Equal(["NB", "1013"], SearchWord.Parse("NB\u00001013\uD800").Select(w => w.Text));
        Assert.Equal(SearchWord.MaxWords, SearchWord.Parse(string.Join(' ', Enumerable.Range(10, 50))).Count);
        Assert.True(SearchWord.Parse(new string('x', 5000)).Single().Text.Length <= SearchWord.MaxLength);
    }

    private static async Task<Dictionary<string, FieldValue>> FieldsAsync(Pipeline p, Guid recordId, params (string Key, string Value)[] add)
    {
        var json = await p.QueryAsync(db => db.SourceRecords.Where(r => r.Id == recordId).Select(r => r.NormalizedJson).SingleAsync());
        var record = Json.Read<SourceRecord>(json);
        var fields = record.Fields.ToDictionary(f => f.Key, f => f.Value);
        foreach (var (key, value) in add) fields[key] = FieldValue.Of(value);
        var changed = Json.Write(record with { Fields = fields });
        await p.QueryAsync(db => db.SourceRecords.Where(r => r.Id == recordId).ExecuteUpdateAsync(s => s.SetProperty(r => r.NormalizedJson, changed)));
        return fields;
    }

    [Fact]
    public async Task A_device_is_found_by_every_value_that_names_it()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var mapping = await p.Services.GetRequiredService<SettingsStore>().MappingAsync();
        await using var db = await p.DbFactory.CreateDbContextAsync();
        Task<SearchHits<DeviceHit>> Find(string q, IReadOnlyCollection<FoundIn>? allowed = null, int limit = 500) => InventorySearch.DevicesAsync(db, SearchWord.Parse(q), mapping, limit, allowed);

        // A device with network adapters that have an address.
        var record = (await db.SourceRecords.AsNoTracking().Where(r => r.DeviceId != null && !r.IsDeleted && r.Hostname != null && r.Serial != null).ToListAsync())
            .Select(r => (Row: r, Record: Json.Read<SourceRecord>(r.NormalizedJson))).First(r => r.Record.Adapters.Any(a => a.IpAddresses is { Count: > 0 }) || r.Record.Adapters.Count > 0);
        var id = record.Row.DeviceId!.Value;
        var device = await db.Devices.AsNoTracking().SingleAsync(d => d.Id == id);
        var mac = record.Record.Adapters[0].Mac;

        foreach (var (query, value) in new[]
        {
            (device.TopdeskName, FoundIn.Name), (device.TopdeskAssetId, FoundIn.AssetId), (record.Row.Hostname!.ToLowerInvariant(), FoundIn.Hostname), (record.Row.Serial!, FoundIn.Serial),
            (mac, FoundIn.Mac), (mac.Replace(":", "-").ToLowerInvariant(), FoundIn.Mac), (mac.Replace(":", ""), FoundIn.Mac), (mac[..8], FoundIn.Mac),
        })
        {
            var hits = await Find(query);
            var hit = hits.Items.FirstOrDefault(h => h.Id == id);
            Assert.True(hit is not null, $"{value}: {query}");
            // The hostname can be the name as well, which is the better hit then.
            if (value is FoundIn.Mac) Assert.Equal(value, Assert.Single(hit.Matches).In);
            Assert.Equal(hits.Items.Count, hits.Total);
        }

        // Users and addresses, as merged from the sources.
        const string merged = """{"primary_user":{"value":"Zoë.Muster@example.ch"},"last_logged_on_user":{"value":"EXAMPLE\\qx.admin"},"ip_address":{"value":"10.77.1.20"},"private_ip_addresses":{"value":"192.168.77.5, 172.31.77.9"}}""";
        await db.Devices.Where(d => d.Id == id).ExecuteUpdateAsync(s => s.SetProperty(d => d.MergedJson, merged));
        foreach (var (query, value) in new[]
        {
            ("zoë.muster", FoundIn.PrimaryUser), ("muster@example", FoundIn.PrimaryUser), ("qx.admin", FoundIn.LastUser), ("10.77.1.20", FoundIn.Ip), ("10.77.", FoundIn.Ip), ("172.31.77.9", FoundIn.Ip),
        })
        {
            var hit = Assert.Single((await Find(query)).Items);
            Assert.Equal((id, value), (hit.Id, Assert.Single(hit.Matches).In));
        }
        // An address is found from its start on, not in the middle of another one.
        Assert.Empty((await Find("0.77.1.20")).Items);

        // All words count, each in any value; what is left out is not found.
        var both = Assert.Single((await Find("qx.admin 10.77.1")).Items);
        Assert.Equal([FoundIn.LastUser, FoundIn.Ip], both.Matches.Select(m => m.In));
        Assert.Empty((await Find("qx.admin nosuchword")).Items);
        Assert.Empty((await Find("qx.admin", [FoundIn.Name, FoundIn.PrimaryUser])).Items);
        Assert.Empty((await Find("10.77.1.20", [FoundIn.Name, FoundIn.PrimaryUser])).Items);

        // Characters with a meaning in a pattern are only characters.
        foreach (var odd in new[] { "%%", "__", @"\\", "'; drop table devices; --", "{0} {9}", "$1" }) Assert.Equal(0, (await Find(odd)).Total);

        // The list on the Devices page finds the same.
        foreach (var q in new[] { "NB", device.TopdeskName, "10.", "qx.admin", "nosuchword" })
        {
            var ids = InventorySearch.DeviceIds(db, SearchWord.Parse(q), mapping);
            var listed = await db.Devices.AsNoTracking().Where(d => ids.Contains(d.Id)).OrderBy(d => d.TopdeskName).Select(d => d.Id).ToListAsync();
            Assert.Equal((await Find(q)).Items.Select(h => h.Id).Order(), listed.Order());
        }

        // The total counts all, whatever the limit.
        var all = await Find("e");
        Assert.Equal(0, all.Total);
        var many = await Find("nb");
        Assert.True(many.Total > 2);
        var few = await Find("nb", limit: 2);
        Assert.Equal((2, many.Total), (few.Items.Count, few.Total));

        // An exact value comes before one that only contains it.
        var others = await db.Devices.Where(d => d.Id != id && d.TopdeskReadAt != null).OrderBy(d => d.Id).Select(d => d.Id).Take(2).ToListAsync();
        await db.Devices.Where(d => d.Id == others[0]).ExecuteUpdateAsync(s => s.SetProperty(d => d.TopdeskName, "ZQ-77-1"));
        await db.Devices.Where(d => d.Id == others[1]).ExecuteUpdateAsync(s => s.SetProperty(d => d.TopdeskName, "ZQ-77"));
        await db.Devices.Where(d => d.Id == id).ExecuteUpdateAsync(s => s.SetProperty(d => d.TopdeskName, "AZQ-77"));
        Assert.Equal(["ZQ-77", "ZQ-77-1", "AZQ-77"], (await Find("zq-77")).Items.Select(h => h.Name));
    }

    [Fact]
    public async Task An_asset_to_link_to_is_found_by_every_field_but_not_by_a_card_key()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var mapping = (await p.Services.GetRequiredService<SettingsStore>().MappingAsync()) with { CardKeyFieldId = "Card_Key" };
        await using var db = await p.DbFactory.CreateDbContextAsync();
        var ids = await db.Devices.Where(d => d.TopdeskReadAt != null).OrderBy(d => d.Id).Select(d => d.Id).Take(3).ToListAsync();
        db.TopdeskOptions.Add(new TopdeskOptionEntity { FieldId = "room", OptionId = "opt-77", Name = "Qz Control Room" });
        await db.SaveChangesAsync();
        var fields = Json.Write(new Dictionary<string, string?> { ["room"] = "opt-77", ["inventory_no"] = "QZ-4711", ["card_key"] = "qzsecretkey", ["empty"] = null });
        await db.Devices.Where(d => d.Id == ids[0]).ExecuteUpdateAsync(s => s.SetProperty(d => d.TopdeskFieldsJson, fields));
        await db.Devices.Where(d => d.Id == ids[1]).ExecuteUpdateAsync(s => s.SetProperty(d => d.MergedJson, """{"model":{"value":"Qzbook 840"},"activity":null}"""));
        await db.Devices.Where(d => d.Id == ids[2]).ExecuteUpdateAsync(s => s.SetProperty(d => d.TopdeskName, "PC-QZ-47"));
        Task<SearchHits<DeviceHit>> Find(string q, IReadOnlyCollection<FoundIn>? allowed) => InventorySearch.DevicesAsync(db, SearchWord.Parse(q), mapping, 20, allowed);

        foreach (var (query, id, value) in new[] { ("qz-4711", ids[0], "QZ-4711"), ("control", ids[0], "Qz Control Room"), ("qzbook", ids[1], "Qzbook 840") })
        {
            var hit = Assert.Single((await Find(query, InventorySearch.EveryField)).Items);
            Assert.Equal((id, new SearchMatch(FoundIn.Field, value)), (hit.Id, Assert.Single(hit.Matches)));
            Assert.Empty((await Find(query, null)).Items);
        }
        // Words in two fields; the name comes before a field that only contains the word.
        Assert.Equal(ids[0], Assert.Single((await Find("4711 control", InventorySearch.EveryField)).Items).Id);
        Assert.Equal([ids[2], ids[0]], (await Find("qz-47", InventorySearch.EveryField)).Items.Select(h => h.Id));
        Assert.Empty((await Find("qzsecret", InventorySearch.EveryField)).Items);
    }

    [Fact]
    public async Task A_device_no_source_reports_is_found_by_what_TOPdesk_knows()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var mapping = await p.Services.GetRequiredService<SettingsStore>().MappingAsync();
        var field = mapping.HardwareTemplates.SelectMany(t => t.Fields).First(f => f.FieldKey == FieldKeys.Hostname).TopdeskFieldId;
        await using var db = await p.DbFactory.CreateDbContextAsync();
        var id = await db.Devices.Where(d => d.TopdeskReadAt != null && !db.SourceRecords.Any(r => r.DeviceId == d.Id)).OrderBy(d => d.TopdeskName).Select(d => d.Id).FirstAsync();
        var fields = Json.Write(new Dictionary<string, string?> { [field] = "zz-only-topdesk", ["unmapped"] = "zz-elsewhere" });
        await db.Devices.Where(d => d.Id == id).ExecuteUpdateAsync(s => s.SetProperty(d => d.TopdeskFieldsJson, fields));

        var hit = Assert.Single((await InventorySearch.DevicesAsync(db, SearchWord.Parse("ZZ-only"), mapping, 5)).Items);
        Assert.Equal((id, new SearchMatch(FoundIn.Hostname, "zz-only-topdesk")), (hit.Id, Assert.Single(hit.Matches)));
        Assert.Equal(0, (await InventorySearch.DevicesAsync(db, SearchWord.Parse("zz-elsewhere"), mapping, 5)).Total);

        // Gone from TOPdesk: no longer in the inventory.
        await db.Devices.Where(d => d.Id == id).ExecuteUpdateAsync(s => s.SetProperty(d => d.TopdeskReadAt, (DateTimeOffset?)null));
        Assert.Equal(0, (await InventorySearch.DevicesAsync(db, SearchWord.Parse("ZZ-only"), mapping, 5)).Total);
    }

    [Fact]
    public async Task Machines_that_are_not_in_TOPdesk_are_found()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        await using var db = await p.DbFactory.CreateDbContextAsync();
        Task<SearchHits<MachineHit>> Find(string q, IReadOnlyCollection<FoundIn>? allowed = null) => InventorySearch.MachinesAsync(db, SearchWord.Parse(q), 50, allowed);

        var cluster = await db.UnknownClusters.AsNoTracking().Where(c => !c.Resolved && c.Hostname != null).OrderBy(c => c.Hostname).FirstAsync();
        var record = await db.SourceRecords.AsNoTracking().Where(r => r.ClusterId == cluster.Id && !r.IsDeleted).OrderBy(r => r.Source).ThenBy(r => r.RecordId).FirstAsync();
        await FieldsAsync(p, record.Id, (FieldKeys.PrimaryUser, "qq.newcomer"), (FieldKeys.IpAddress, "10.99.88.7"));

        var byName = (await Find(cluster.Hostname!)).Items.First();
        Assert.Equal((cluster.Id, (Guid?)null, cluster.Hostname), (byName.ClusterId, byName.RecordId, byName.Name));
        Assert.Equal(cluster.Id, Assert.Single((await Find("qq.newcomer")).Items).ClusterId);
        Assert.Equal(FoundIn.Ip, Assert.Single(Assert.Single((await Find("10.99.88")).Items).Matches).In);
        Assert.Empty((await Find("qq.newcomer", [FoundIn.Hostname])).Items);

        // It has an asset now.
        await db.UnknownClusters.Where(c => c.Id == cluster.Id).ExecuteUpdateAsync(s => s.SetProperty(c => c.Resolved, true));
        Assert.Empty((await Find("qq.newcomer")).Items);

        // Left out on purpose: found too, so nobody looks for it in vain.
        var outside = await db.SourceRecords.AsNoTracking().Where(r => r.DeviceId == null && !r.IsDeleted && r.MatchOutcome == "OutOfScope" && r.Hostname != null).OrderBy(r => r.Hostname).FirstOrDefaultAsync();
        if (outside is null)
        {
            await db.SourceRecords.Where(r => r.Id == record.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.MatchOutcome, "OutOfScope"));
            outside = await db.SourceRecords.AsNoTracking().SingleAsync(r => r.Id == record.Id);
        }
        var left = (await Find(outside.Hostname!)).Items.Single(h => h.RecordId == outside.Id);
        Assert.Equal(((Guid?)null, outside.Hostname), (left.ClusterId, left.Name));
        await db.SourceRecords.Where(r => r.Id == outside.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.IsDeleted, true));
        Assert.DoesNotContain((await Find(outside.Hostname!)).Items, h => h.RecordId == outside.Id);
    }

    [Fact]
    public async Task Software_and_alerts_are_found()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        await using var db = await p.DbFactory.CreateDbContextAsync();
        var x = await (from v in db.SoftwareVersions join s in db.SoftwareProducts on v.ProductId equals s.Id where v.InstallCount > 0 && !s.Excluded && v.Version.Length > 2 orderby s.DisplayName, v.Version select new { s.Id, s.DisplayName, s.Publisher, v.Version }).FirstAsync();
        var devices = await (from s in db.DeviceSoftware join v in db.SoftwareVersions on s.VersionId equals v.Id where v.ProductId == x.Id select s.DeviceId).Distinct().CountAsync();

        var hit = (await InventorySearch.SoftwareAsync(db, SearchWord.Parse(x.DisplayName), 20)).Items.First(h => h.Id == x.Id);
        Assert.Equal((x.DisplayName, x.Publisher, null, devices, true), (hit.Product, hit.Publisher, hit.Version, hit.Devices, hit.Tracked));
        Assert.Equal(x.Version, (await InventorySearch.SoftwareAsync(db, SearchWord.Parse($"{x.DisplayName} {x.Version}"), 20)).Items.First(h => h.Id == x.Id).Version);
        // A version alone finds no product.
        Assert.DoesNotContain((await InventorySearch.SoftwareAsync(db, SearchWord.Parse(x.Version), 20)).Items, h => h.Id == x.Id && !h.Product.Contains(x.Version, StringComparison.Ordinal));

        await db.SoftwareProducts.Where(s => s.Id == x.Id).ExecuteUpdateAsync(s => s.SetProperty(s => s.Excluded, true));
        Assert.False((await InventorySearch.SoftwareAsync(db, SearchWord.Parse(x.DisplayName), 20)).Items.First(h => h.Id == x.Id).Tracked);
        Assert.DoesNotContain((await InventorySearch.SoftwareAsync(db, SearchWord.Parse(x.DisplayName), 20, untracked: false)).Items, h => h.Id == x.Id);

        var alert = await db.Alerts.AsNoTracking().Where(a => a.Status == "open").OrderBy(a => a.Id).FirstAsync();
        Task<SearchHits<AlertHit>> Alerts(string[]? types = null) => InventorySearch.AlertsAsync(db, SearchWord.Parse(alert.Title), 20, types);
        Assert.Contains((await Alerts()).Items, a => a.Id == alert.Id);
        Assert.Contains((await Alerts([alert.Type])).Items, a => a.Id == alert.Id);
        Assert.Empty((await Alerts([])).Items);
        await db.Alerts.Where(a => a.Id == alert.Id).ExecuteUpdateAsync(s => s.SetProperty(a => a.Status, "resolved"));
        Assert.DoesNotContain((await Alerts()).Items, a => a.Id == alert.Id);
    }
}
