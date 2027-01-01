using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using TopFeed.Core.Dns;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Reporting;
using TopFeed.Infrastructure.Sync;
using TopFeed.Infrastructure.Topdesk;
using TopFeed.Sources.Fake;

namespace TopFeed.Integration.Tests;

/// <summary>What the page "New in the inventory" lists, and above all what it does not.</summary>
[Collection("pipeline")]
public sealed class InventoryNewsTests
{
    private static readonly NewsCounts Nothing = new(0, 0, 0, 0, 0);
    private static DateTimeOffset Month => InventoryNews.Since(30, DateTimeOffset.UtcNow);

    private static SoftwareItem Item(string name, string version, string publisher = "News Vendor") => new(name, version, publisher);
    private static Task<NewsCounts> CountAsync(Pipeline p) => p.QueryAsync(db => InventoryNews.CountAsync(db, Month));
    private static Task<List<NewProduct>> ProductsAsync(Pipeline p) => p.QueryAsync(db => InventoryNews.Products(db, Month).ToListAsync());
    private static Task<List<NewVersion>> VersionsAsync(Pipeline p) => p.QueryAsync(db => InventoryNews.Versions(db, Month).ToListAsync());
    private static Task<List<NewInstallation>> InstallationsAsync(Pipeline p) => p.QueryAsync(db => InventoryNews.Installations(db, Month).ToListAsync());

    [Fact]
    public async Task The_first_sync_brings_nothing_new_and_an_asset_made_later_is_new_until_it_is_archived()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        Assert.True(await p.QueryAsync(db => db.DeviceSoftware.AnyAsync()));
        Assert.Equal(Nothing, await CountAsync(p));

        var template = await p.QueryAsync(db => db.Devices.Where(d => d.TemplateKey != null).GroupBy(d => d.TopdeskTemplateId).OrderByDescending(g => g.Count()).Select(g => g.Key!).FirstAsync());
        var id = await p.Topdesk.CreateAssetAsync(template, "NEWS-1", new Dictionary<string, string?>(), default);
        await p.RunAsync();
        var asset = Assert.Single(await p.QueryAsync(db => InventoryNews.Assets(db, Month).ToListAsync()));
        Assert.Equal("NEWS-1", asset.Name);
        Assert.Empty(await p.QueryAsync(db => InventoryNews.Assets(db, asset.At.AddSeconds(1)).ToListAsync()));
        await p.Topdesk.ArchiveAssetAsync(id, null, default);
        await p.RunAsync();
        Assert.Equal(Nothing, await CountAsync(p));
    }

    [Fact]
    public async Task The_assets_of_a_template_that_is_mapped_later_were_there_before()
    {
        await using var p = await Pipeline.CreateAsync();
        var settings = p.Services.GetRequiredService<SettingsStore>();
        var mapping = await settings.MappingAsync();
        await settings.SetAsync(SettingKeys.TopdeskMapping, mapping with { HardwareTemplates = mapping.HardwareTemplates.Take(1).ToList() }, "test");
        await p.RunAsync();
        var before = await p.QueryAsync(db => db.Devices.CountAsync());
        await settings.SetAsync(SettingKeys.TopdeskMapping, mapping, "test");
        await p.RunAsync();
        Assert.True(await p.QueryAsync(db => db.Devices.CountAsync()) > before);
        Assert.Empty(await p.QueryAsync(db => InventoryNews.Assets(db, Month).ToListAsync()));
    }

    [Fact]
    public async Task A_new_product_an_update_and_an_installation_are_told_apart()
    {
        await using var p = await Pipeline.CreateAsync();
        var pc = await SoftwareDatesTests.Computer.CreateAsync(p);
        // The first list of Intune on this device: nobody knows since when it is there.
        await pc.ReportAsync([Item("Old Tool", "1.0")], [Item("Intune Tool", "3.0")]);
        var known = await CountAsync(p);

        await pc.ReportAsync([Item("Old Tool", "1.0"), Item("Fresh Tool", "1.0")], [Item("Intune Tool", "3.0")]);
        var product = Assert.Single(await ProductsAsync(p), x => x.Name == "Fresh Tool");
        Assert.Equal(("News Vendor", 1), (product.Publisher, product.Devices));
        var install = Assert.Single(await InstallationsAsync(p), x => x.Product == "Fresh Tool");
        Assert.Equal((pc.Id, "1.0", product.Id), (install.DeviceId, install.Version, install.ProductId));
        // The version of a new product is no news of its own.
        Assert.DoesNotContain(await VersionsAsync(p), v => v.Product == "Fresh Tool");
        Assert.DoesNotContain(await ProductsAsync(p), x => x.Name is "Intune Tool");
        Assert.DoesNotContain(await InstallationsAsync(p), x => x.Product is "Intune Tool");

        // An update: a new version, no new product and no new installation.
        await pc.ReportAsync([Item("Old Tool", "1.0"), Item("Fresh Tool", "1.0")], [Item("Intune Tool", "3.1")]);
        var version = Assert.Single(await VersionsAsync(p), v => v.Product == "Intune Tool");
        Assert.Equal(("3.1", 1), (version.Version, version.Devices));
        Assert.DoesNotContain(await InstallationsAsync(p), x => x.Product == "Intune Tool");

        // Once more with zeros at the end: the same version.
        await pc.ReportAsync([Item("Old Tool", "1.0"), Item("Fresh Tool", "1.0.0")], [Item("Intune Tool", "3.1.0.0")]);
        Assert.Equal(known with { Products = known.Products + 1, Versions = known.Versions + 1, Installations = known.Installations + 1 }, await CountAsync(p));

        // An update of a product that is new in a long period, but not in a short one, is listed in both.
        var came = DateTimeOffset.UtcNow.AddDays(-20);
        await p.QueryAsync(db => db.SoftwareProducts.Where(x => x.Id == product.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.CreatedAt, came)));
        await p.QueryAsync(db => db.SoftwareVersions.Where(x => x.ProductId == product.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.CreatedAt, came)));
        await p.QueryAsync(db => db.DeviceSoftware.Where(x => db.SoftwareVersions.Any(v => v.Id == x.VersionId && v.ProductId == product.Id)).ExecuteUpdateAsync(s => s.SetProperty(x => x.FirstReportedAt, came)));
        await pc.ReportAsync([Item("Old Tool", "1.0"), Item("Fresh Tool", "2.0")], [Item("Intune Tool", "3.1.0.0")]);
        foreach (var (days, isNew) in new[] { (7, false), (30, true) })
        {
            var since = InventoryNews.Since(days, DateTimeOffset.UtcNow);
            Assert.Equal(isNew, await p.QueryAsync(db => InventoryNews.Products(db, since).AnyAsync(x => x.Name == "Fresh Tool")));
            Assert.Equal(["2.0"], await p.QueryAsync(db => InventoryNews.Versions(db, since).Where(x => x.Product == "Fresh Tool").Select(x => x.Version).ToListAsync()));
        }
    }

    [Fact]
    public async Task A_product_that_only_gets_another_name_is_not_new_and_keeps_its_date()
    {
        await using var p = await Pipeline.CreateAsync();
        var pc = await SoftwareDatesTests.Computer.CreateAsync(p);
        // The one of Intune is in the first list of this source, the other one comes later.
        SoftwareItem[] intune = [Item("Old Tool", "1.0")], agent = [Item("Other Tool", "2.0"), Item("Added Tool", "4.0")];
        await pc.ReportAsync([Item("Other Tool", "2.0")], intune);
        await pc.ReportAsync(agent, intune);
        Assert.Equal((true, false), ((await pc.OnlyAsync("Old Tool")).Row.AlreadyThere, (await pc.OnlyAsync("Added Tool")).Row.AlreadyThere));
        var at = DateTimeOffset.UtcNow.AddDays(-50);
        await p.QueryAsync(db => db.SoftwareProducts.ExecuteUpdateAsync(s => s.SetProperty(x => x.CreatedAt, at)));
        await p.QueryAsync(db => db.SoftwareVersions.ExecuteUpdateAsync(s => s.SetProperty(x => x.CreatedAt, at)));
        await pc.FirstReportedAsync(at);
        Assert.Equal(Nothing, await CountAsync(p));
        var first = (await pc.OnlyAsync("Added Tool")).Row.FirstReportedAt;

        var settings = p.Services.GetRequiredService<SettingsStore>();
        var rules = await settings.RulesAsync();
        await settings.SetAsync(SettingKeys.Rules, rules with { SoftwareAliases = new(StringComparer.OrdinalIgnoreCase) { ["Old Tool"] = "Company Tool", ["Added Tool"] = "Company Extra" } }, "test");
        await pc.ReportAsync(agent, intune);
        Assert.True((await pc.OnlyAsync("Company Tool")).Row is { AlreadyThere: true, VersionAlreadyThere: true });
        var extra = (await pc.OnlyAsync("Company Extra")).Row;
        Assert.Equal((first, false), (extra.FirstReportedAt, extra.AlreadyThere));
        Assert.Equal(Nothing, await CountAsync(p));
        // And back.
        await settings.SetAsync(SettingKeys.Rules, rules, "test");
        await pc.ReportAsync(agent, intune);
        Assert.Equal(first, (await pc.OnlyAsync("Added Tool")).Row.FirstReportedAt);
        Assert.Equal(Nothing, await CountAsync(p));

        // Something else by the same publisher instead of it is an installation.
        await pc.ReportAsync([Item("Other Tool", "2.0"), Item("Third Tool", "9.0")], intune);
        Assert.Equal(["Third Tool"], (await InstallationsAsync(p)).Select(i => i.Product));
        Assert.Equal(["Third Tool"], (await ProductsAsync(p)).Select(i => i.Name));
    }

    [Fact]
    public async Task Merged_products_and_versions_are_as_old_as_the_oldest_of_them()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        await using var db = await p.DbFactory.CreateDbContextAsync();
        var device = await db.Devices.Where(d => d.TopdeskReadAt != null && !d.TopdeskArchived).Select(d => d.Id).FirstAsync();
        DateTimeOffset now = DateTimeOffset.UtcNow, old = now.AddDays(-60);
        // The one with the TOPdesk asset stays, and it is the younger one.
        foreach (var (key, name, version, at, asset) in new[] { ("name:a", "Merge Tool", "1.0", old, null), ("name:b", "Merge Tool", "1.0.0", now, "asset-1") })
        {
            var product = new SoftwareProductEntity { Id = Guid.CreateVersion7(), ProductKey = key, DisplayName = name, Publisher = "News Vendor", CreatedAt = at };
            var v = new SoftwareVersionEntity { Id = Guid.CreateVersion7(), ProductId = product.Id, Version = version, CreatedAt = at, TopdeskAssetId = asset };
            db.AddRange(product, v, new DeviceSoftwareEntity { DeviceId = device, VersionId = v.Id, Source = "PushAgent", FirstReportedAt = at });
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(1, (await ProductCatalog.MergeSameNamedAsync(db, default)).Merged);
        db.ChangeTracker.Clear();
        Assert.Equal(1, (await ProductCatalog.MergeSameVersionsAsync(db, default)).Merged);
        var kept = await db.SoftwareProducts.AsNoTracking().SingleAsync(x => x.DisplayName == "Merge Tool");
        Assert.InRange(kept.CreatedAt, old.AddSeconds(-1), old.AddSeconds(1));
        Assert.InRange((await db.SoftwareVersions.AsNoTracking().SingleAsync(v => v.ProductId == kept.Id)).CreatedAt, old.AddSeconds(-1), old.AddSeconds(1));
        Assert.Equal(Nothing, await InventoryNews.CountAsync(db, Month));
    }

    [Fact]
    public async Task A_name_added_to_a_zone_is_new_with_the_device_it_leads_to()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        await using var db = await p.DbFactory.CreateDbContextAsync();
        var server = FakeFleet.Default.Devices.First(d => d.Kind == FakeKind.VirtualServer && d.InVCenter && d.Ip is not null && d.InAd);
        DnsEntry host = new("srv.a.example.ch", DnsType.A, server.Ip!), alias = new("www.a.example.ch", DnsType.CNAME, "srv.a.example.ch"), nowhere = new("gone.a.example.ch", DnsType.A, "192.0.2.77");
        var now = DateTimeOffset.UtcNow;
        async Task ReadAsync(DateTimeOffset at, params DnsEntry[] entries)
        {
            foreach (var integration in new[] { "ad", "ad-2" }) await DnsNames.StoreAsync(db, integration, new([new("a.example.ch", entries)], IsComplete: true), at, default);
            await DnsNames.AssignAsync(db, ["ad", "ad-2"], [], default);
        }
        await ReadAsync(now.AddDays(-10), host);
        Assert.Empty(await InventoryNews.DnsNamesAsync(db, Month));
        await ReadAsync(now.AddDays(-3), host, alias);
        await ReadAsync(now, host, alias, nowhere);
        // Two integrations read the zone, each name is listed once, the newest first.
        var names = await InventoryNews.DnsNamesAsync(db, Month);
        Assert.Equal(["gone.a.example.ch", "www.a.example.ch"], names.Select(n => n.Name));
        Assert.Empty(names[0].Devices);
        Assert.Equal((DnsType.CNAME, "srv.a.example.ch", "a.example.ch"), (names[1].Type, names[1].PointsTo, names[1].Zone));
        Assert.Equal(await db.Devices.Where(d => d.DnsNamesJson != null).Select(d => d.Id).SingleAsync(), Assert.Single(names[1].Devices).Id);
        Assert.Equal(["gone.a.example.ch"], (await InventoryNews.DnsNamesAsync(db, now.AddDays(-1))).Select(n => n.Name));
        Assert.Equal(2, (await CountAsync(p)).DnsNames);
    }

    [Fact]
    public async Task After_the_update_from_an_older_version_only_what_is_known_to_be_new_is_listed()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        await using var db = await p.DbFactory.CreateDbContextAsync();
        var template = await db.Devices.Where(d => d.TemplateKey != null).GroupBy(d => d.TopdeskTemplateId).OrderByDescending(g => g.Count()).Select(g => g.Key!).FirstAsync();
        await p.Topdesk.CreateAssetAsync(template, "NEWS-2", new Dictionary<string, string?>(), default);
        await p.RunAsync();
        var migrations = db.Database.GetMigrations().ToList();
        await db.GetService<IMigrator>().MigrateAsync(migrations[migrations.IndexOf(migrations.Single(m => m.EndsWith("_InventoryNews", StringComparison.Ordinal))) - 1]);
        await db.Database.MigrateAsync();
        Assert.Equal(["NEWS-2"], await InventoryNews.Assets(db, Month).Select(a => a.Name).ToListAsync());
        Assert.Equal(Nothing with { Assets = 1 }, await CountAsync(p));
    }

    [Fact]
    public void Today_starts_at_midnight()
    {
        var now = new DateTimeOffset(2026, 11, 5, 12, 30, 0, TimeSpan.Zero);
        Assert.Equal(TimeSpan.Zero, TimeZoneInfo.ConvertTime(InventoryNews.Since(1, now), LocalTime.Zone).TimeOfDay);
        Assert.InRange(now - InventoryNews.Since(1, now), TimeSpan.Zero, TimeSpan.FromDays(1));
        Assert.Equal(now.AddDays(-7), InventoryNews.Since(7, now));
    }
}
