using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TopFeed.Core.Merging;
using TopFeed.Core.Model;
using TopFeed.Core.Reconciliation;
using TopFeed.Host.Card;
using TopFeed.Infrastructure.Explore;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using TopFeed.Infrastructure.Topdesk;
using TopFeed.Infrastructure.Warranties;

namespace TopFeed.Integration.Tests;

/// <summary>The warranty of Lenovo devices in the whole pipeline (demo data), and the links of a device.</summary>
[Collection("pipeline")]
public sealed class WarrantyTests
{
    private static Task<string> AddLenovoAsync(Pipeline p, bool fake = true, Dictionary<string, string>? secrets = null) => AddAsync(p, "lenovo", fake, secrets);

    private static async Task<string> AddAsync(Pipeline p, string id, bool fake, Dictionary<string, string>? secrets)
    {
        await p.Services.GetRequiredService<IntegrationStore>().SaveAsync(
            new IntegrationEntity { Id = id, Type = nameof(IntegrationType.Lenovo), Name = "Lenovo warranty", Enabled = true, UseFake = fake, IntervalMinutes = 60 }, secrets ?? [], "test");
        return id;
    }

    private static string? Merged(DeviceEntity d, string key) => Json.Read<Dictionary<string, MergedField>>(d.MergedJson).GetValueOrDefault(key)?.Value;

    private static async Task<List<DeviceEntity>> LenovoDevicesAsync(Pipeline p) =>
        (await p.QueryAsync(db => db.Devices.AsNoTracking().Where(d => d.TopdeskReadAt != null && !d.TopdeskArchived).ToListAsync()))
        .Where(d => DeviceLinks.IsLenovo(Merged(d, FieldKeys.Manufacturer), Merged(d, FieldKeys.Serial))).ToList();

    [Fact]
    public async Task Lenovo_devices_in_TOPdesk_get_their_warranty_in_the_same_run_and_are_asked_for_once()
    {
        await using var p = await Pipeline.CreateAsync();
        await AddLenovoAsync(p);
        var first = await p.RunAsync();
        var devices = await LenovoDevicesAsync(p);
        Assert.NotEmpty(devices);
        var stored = await p.QueryAsync(db => db.Warranties.AsNoTracking().ToDictionaryAsync(w => w.Serial));
        Assert.Contains($"Lenovo warranty: {stored.Count} serial numbers looked up", first.Summary);

        // Exactly the devices with an asset: nothing is sent about the others.
        var linked = await p.QueryAsync(db => db.SourceRecords.AsNoTracking().Where(r => r.DeviceId != null && !r.IsDeleted && r.Serial != null).Select(r => r.Serial!).ToListAsync());
        Assert.Subset(linked.ToHashSet(), stored.Keys.ToHashSet());
        Assert.Superset(devices.Select(d => Merged(d, FieldKeys.Serial)!).ToHashSet(), stored.Keys.ToHashSet());

        foreach (var d in devices)
        {
            var w = stored[Merged(d, FieldKeys.Serial)!].Read();
            foreach (var key in new[] { FieldKeys.WarrantyStart, FieldKeys.WarrantyEnd, FieldKeys.WarrantyName, FieldKeys.ShippedOn })
                Assert.Equal(w?.Fields().Where(f => f.Key == key).Select(f => f.Value).SingleOrDefault(), Merged(d, key));
        }
        Assert.Contains(devices, d => Merged(d, FieldKeys.WarrantyEnd) is not null);
        var others = await p.QueryAsync(db => db.Devices.AsNoTracking().ToListAsync());
        Assert.All(others.Where(d => devices.All(l => l.Id != d.Id)), d => Assert.Null(Merged(d, FieldKeys.WarrantyEnd)));

        // The integration shows how many warranties are known, and the next run asks for nothing and merges nothing.
        var second = await p.RunAsync();
        Assert.Contains("Lenovo warranty: 0 serial numbers looked up", second.Summary);
        Assert.Contains("Devices merged: 0", second.Summary);
        var row = await p.QueryAsync(db => db.Integrations.AsNoTracking().SingleAsync(i => i.Id == "lenovo"));
        Assert.Equal(stored.Values.Count(w => w.Found), row.LastRecordCount);
        Assert.Null(row.LastError);
    }

    [Fact]
    public async Task A_warranty_is_asked_for_again_after_a_month_and_an_unknown_device_after_a_week()
    {
        await using var p = await Pipeline.CreateAsync();
        await AddLenovoAsync(p);
        await p.RunAsync();
        var found = await p.QueryAsync(db => db.Warranties.CountAsync(w => w.Found));
        var unknown = await p.QueryAsync(db => db.Warranties.CountAsync(w => !w.Found));
        async Task<string> AfterAsync(int days)
        {
            var at = DateTimeOffset.UtcNow.AddDays(-days);
            await p.QueryAsync(db => db.Warranties.ExecuteUpdateAsync(s => s.SetProperty(w => w.CheckedAt, at)));
            return (await p.RunAsync()).Summary;
        }
        Assert.Contains("Lenovo warranty: 0 serial", await AfterAsync(6));
        Assert.Contains($"Lenovo warranty: {unknown} serial", await AfterAsync(8));
        var month = await AfterAsync(31);
        Assert.Contains($"Lenovo warranty: {found + unknown} serial numbers looked up ({found} found, 0 changed)", month);
        Assert.Contains("Devices merged: 0", month); // the same dates again are no change

        // Another answer than the one stored changes the device in the same run.
        var device = (await LenovoDevicesAsync(p)).First(d => Merged(d, FieldKeys.WarrantyEnd) is not null);
        var (serial, end) = (Merged(device, FieldKeys.Serial)!, Merged(device, FieldKeys.WarrantyEnd));
        await p.QueryAsync(async db =>
        {
            var w = await db.Warranties.SingleAsync(x => x.Serial == serial);
            w.PeriodsJson = Json.Write(new[] { new WarrantyPeriod("Old", "Base", new(2020, 1, 1), new(2021, 1, 1)) });
            w.CheckedAt = DateTimeOffset.UtcNow.AddDays(-31);
            await db.Devices.Where(d => d.Id == device.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.Dirty, true));
            return await db.SaveChangesAsync();
        });
        Assert.Contains("1 changed", (await p.RunAsync()).Summary);
        Assert.Equal(end, Merged((await LenovoDevicesAsync(p)).Single(d => d.Id == device.Id), FieldKeys.WarrantyEnd));
    }

    [Fact]
    public async Task A_large_fleet_is_spread_over_several_runs()
    {
        await using var p = await Pipeline.CreateAsync();
        await AddLenovoAsync(p);
        var limit = WarrantyLookup.MaxPerRun;
        try
        {
            WarrantyLookup.MaxPerRun = 3;
            Assert.Contains("3 serial numbers looked up", (await p.RunAsync()).Summary);
            Assert.Contains("left for the next runs", (await p.RunAsync()).Summary);
            Assert.Equal(6, await p.QueryAsync(db => db.Warranties.CountAsync()));
        }
        finally { WarrantyLookup.MaxPerRun = limit; }
    }

    [Fact]
    public async Task The_warranty_end_is_written_to_a_date_field_once()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        p.Topdesk.DatesAsTimestamps = true;
        await AddLenovoAsync(p);
        var settings = p.Services.GetRequiredService<SettingsStore>();
        var mapping = await settings.MappingAsync();
        await settings.SetAsync(SettingKeys.TopdeskMapping, mapping with
        {
            HardwareTemplates = mapping.HardwareTemplates.Select(t => t with
            {
                Fields = [.. t.Fields, new(FieldKeys.WarrantyEnd, "warranty_end"), new(FieldKeys.WarrantyName, "warranty_service")],
            }).ToList(),
        }, "test");
        await p.RunAsync();
        await p.RunAsync();
        List<FakeTopdeskWrite> Writes() => p.Topdesk.Writes.Where(w => w.Payload.ContainsKey("warranty_end")).ToList();
        var written = Writes();
        Assert.NotEmpty(written);
        Assert.Equal(written.Count, written.Select(w => w.Target).Distinct().Count());
        var devices = (await LenovoDevicesAsync(p)).ToDictionary(d => d.TopdeskAssetId!);
        Assert.All(written, w => Assert.Equal(Merged(devices[w.Target], FieldKeys.WarrantyEnd), w.Payload["warranty_end"]));

        // TOPdesk returns the day as a timestamp: neither written again nor taken for a change made by a person.
        await p.QueryAsync(db => db.Devices.ExecuteUpdateAsync(s => s.SetProperty(d => d.Dirty, true)));
        await p.RunAsync();
        await p.RunAsync();
        Assert.Equal(written.Count, Writes().Count);
        Assert.Equal(0, await p.QueryAsync(db => db.Alerts.CountAsync(a => a.Details.Contains("warranty_end") || a.Details.Contains("Warranty end") || a.Title.Contains("arranty"))));
    }

    [Fact]
    public async Task Without_a_client_id_only_the_warranty_fails_and_deleting_the_integration_forgets_everything()
    {
        await using var p = await Pipeline.CreateAsync();
        await AddLenovoAsync(p);
        await p.RunAsync();
        Assert.True(await p.QueryAsync(db => db.Warranties.AnyAsync(w => w.Found)));

        // Real, but without its secret: the request is refused before anything is sent.
        await p.QueryAsync(async db =>
        {
            await db.Warranties.ExecuteUpdateAsync(s => s.SetProperty(w => w.CheckedAt, DateTimeOffset.UtcNow.AddDays(-90)));
            return await db.Integrations.Where(i => i.Id == "lenovo").ExecuteUpdateAsync(s => s.SetProperty(i => i.UseFake, false));
        });
        var run = await p.Orchestrator.RunAsync("manual");
        Assert.Equal("partial", run.Status);
        Assert.Contains("Lenovo warranty: FAILED", run.Summary);
        Assert.NotNull(await p.QueryAsync(db => db.Integrations.Where(i => i.Id == "lenovo").Select(i => i.LastError).SingleAsync()));
        Assert.Contains(await LenovoDevicesAsync(p), d => Merged(d, FieldKeys.WarrantyEnd) is not null); // what is known stays

        await p.Services.GetRequiredService<IntegrationStore>().DeleteAsync("lenovo", "test");
        await p.RunAsync();
        Assert.Equal(0, await p.QueryAsync(db => db.Warranties.CountAsync()));
        Assert.DoesNotContain(await LenovoDevicesAsync(p), d => Merged(d, FieldKeys.WarrantyEnd) is not null);
    }

    [Fact]
    public async Task Only_one_Lenovo_integration_and_no_unsafe_session_link()
    {
        await using var p = await Pipeline.CreateAsync();
        var store = p.Services.GetRequiredService<IntegrationStore>();
        await AddLenovoAsync(p);
        IntegrationEntity New(string id, IntegrationType type, string settings = "{}") =>
            new() { Id = id, Type = type.ToString(), Name = id, Enabled = true, UseFake = true, IntervalMinutes = 60, SettingsJson = settings };
        Assert.Contains("Only one", await store.ValidateAsync(New("lenovo-2", IntegrationType.Lenovo)));
        static string Link(string link) => Json.Write(new Dictionary<string, string> { ["deployment"] = "onprem", ["gatewayUrl"] = "https://splashtop.corp.example.ch", ["sessionLink"] = link });
        Assert.NotNull(await store.ValidateAsync(New("st-2", IntegrationType.Splashtop, Link("https://elsewhere.example/{uuid}"))));
        Assert.Null(await store.ValidateAsync(New("st-2", IntegrationType.Splashtop, Link("st-business://com.splashtop.business?uuid={uuid}"))));
        Assert.Null(await store.ValidateAsync(New("st-2", IntegrationType.Splashtop)));
    }

    [Fact]
    public async Task The_card_and_Explore_show_the_warranty_and_the_links()
    {
        await using var p = await Pipeline.CreateAsync();
        await AddLenovoAsync(p);
        await p.QueryAsync(db => db.Integrations.Where(i => i.Id == "splashtop").ExecuteUpdateAsync(s => s.SetProperty(i => i.SettingsJson,
            """{"deployment":"onprem","gatewayUrl":"https://splashtop.corp.example.ch","sessionLink":"st-business://com.splashtop.business?uuid={uuid}"}""")));
        await p.RunAsync();
        var devices = await LenovoDevicesAsync(p);
        var splashtop = await p.QueryAsync(db => db.SourceRecords.AsNoTracking().Where(r => r.Source == "Splashtop" && r.DeviceId != null && !r.IsDeleted).ToListAsync());
        var both = devices.First(d => Merged(d, FieldKeys.WarrantyEnd) is not null && splashtop.Any(r => r.DeviceId == d.Id));
        var cards = new AssetCardService(p.DbFactory, p.Services.GetRequiredService<IntegrationStore>(), p.Services.GetRequiredService<SettingsStore>());
        async Task<DeviceAssetCard> CardAsync(DeviceEntity d) => (DeviceAssetCard)(await cards.LoadAsync(d.TopdeskAssetId!, false, default))!;

        var card = await CardAsync(both);
        Assert.Equal(["Start session", "Splashtop web console", "Lenovo page"], card.Links.Select(l => l.Text));
        Assert.Equal([true, false, false], card.Links.Select(l => l.StartsApp));
        var record = splashtop.Where(r => r.DeviceId == both.Id).MaxBy(r => r.LastSeenAt)!;
        Assert.Equal("st-business://com.splashtop.business?uuid=" + Uri.EscapeDataString(record.RecordId), card.Links[0].Url);
        Assert.StartsWith("https://splashtop.corp.example.ch", card.Links[1].Url);
        Assert.Equal("https://pcsupport.lenovo.com/products/" + Merged(both, FieldKeys.Serial)!.ToLowerInvariant(), card.Links[2].Url);
        Assert.Contains(Merged(both, FieldKeys.WarrantyEnd)!, card.Facts.Single(f => f.Label == "Warranty").Value);

        // A device in no Splashtop whose manufacturer has no page: no links, and no line for a warranty.
        var neither = await p.QueryAsync(db => db.Devices.AsNoTracking().Where(d => d.TopdeskReadAt != null && !d.TopdeskArchived && d.LastSeenAt != null).ToListAsync());
        var plain = await CardAsync(neither.First(d => Merged(d, FieldKeys.Manufacturer) == "HP" && splashtop.All(r => r.DeviceId != d.Id)));
        Assert.Empty(plain.Links);
        Assert.DoesNotContain(plain.Facts, f => f.Label == "Warranty");

        var mapping = await p.Services.GetRequiredService<SettingsStore>().MappingAsync();
        var data = await p.QueryAsync(db => ExploreLoader.LoadAsync(db, mapping, new Dictionary<string, (string, string)>(), s => s, DateTimeOffset.UtcNow, default));
        var row = data.Devices.Single(d => d.Id == both.Id);
        Assert.Equal(Merged(both, FieldKeys.WarrantyEnd), ExploreEngine.DeviceValue(row, ExploreFields.WarrantyEnd));
        Assert.Equal(Merged(both, FieldKeys.WarrantyName), ExploreEngine.DeviceValue(row, ExploreFields.WarrantyName));
    }
}
