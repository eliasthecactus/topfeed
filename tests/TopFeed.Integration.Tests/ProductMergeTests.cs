using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TopFeed.Core.Software;
using TopFeed.Infrastructure;
using TopFeed.Sources.Fake;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using TopFeed.Infrastructure.Topdesk;

namespace TopFeed.Integration.Tests;

[Collection("pipeline")]
public sealed class ProductMergeTests
{
    [Fact]
    public void A_product_reported_under_another_key_is_found_by_its_name_and_publisher()
    {
        var stored = new SoftwareProductEntity { Id = Guid.CreateVersion7(), ProductKey = "name:7-zip|7-zip", DisplayName = "7-Zip", Publisher = "7-Zip" };
        var index = ProductCatalog.Index([stored]);
        Assert.True(ProductCatalog.TryFind(index, new ProductKey("msi:23170f69-40c1-2702-2301-000001000000", "7-Zip", "7-Zip"), out var found));
        Assert.Same(stored, found);
        Assert.False(ProductCatalog.TryFind(index, new ProductKey("msi:x", "7-Zip", "Igor Pavlov"), out _));
    }

    [Fact]
    public async Task Products_of_the_same_name_become_one_with_the_installations_and_the_TOPdesk_asset_of_both()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        var kept = await p.QueryAsync(db => db.SoftwareVersions.Where(v => v.TopdeskAssetId != null && v.InstallCount > 0).OrderBy(v => v.Id).FirstAsync());
        var product = await p.QueryAsync(db => db.SoftwareProducts.FirstAsync(x => x.Id == kept.ProductId));
        var device = await p.QueryAsync(db => db.Devices.Where(d => !db.DeviceSoftware.Any(s => s.DeviceId == d.Id && s.VersionId == kept.Id) && d.TopdeskReadAt != null)
            .OrderBy(d => d.Id).Select(d => d.Id).FirstAsync());

        // The same product under an MSI key, created later: the same version on another device, and a version of its own.
        Guid twin = Guid.CreateVersion7(), sameVersion = Guid.CreateVersion7(), ownVersion = Guid.CreateVersion7();
        await p.QueryAsync(db =>
        {
            db.SoftwareProducts.Add(new SoftwareProductEntity { Id = twin, ProductKey = "msi:twin", DisplayName = product.DisplayName.ToUpperInvariant(), Publisher = product.Publisher, CreatedAt = DateTimeOffset.UtcNow });
            db.SoftwareVersions.AddRange(
                new SoftwareVersionEntity { Id = sameVersion, ProductId = twin, Version = kept.Version, SourcesCsv = "Intune", CreatedAt = DateTimeOffset.UtcNow },
                new SoftwareVersionEntity { Id = ownVersion, ProductId = twin, Version = "0.0.1-twin", SourcesCsv = "Intune", CreatedAt = DateTimeOffset.UtcNow });
            db.DeviceSoftware.AddRange(
                new DeviceSoftwareEntity { DeviceId = device, VersionId = sameVersion, Source = "Intune", LastSeenAt = DateTimeOffset.UtcNow },
                new DeviceSoftwareEntity { DeviceId = device, VersionId = ownVersion, Source = "Intune", LastSeenAt = DateTimeOffset.UtcNow });
            return db.SaveChangesAsync();
        });

        var result = await ProductCatalog.MergeSameNamedAsync(await p.DbFactory.CreateDbContextAsync(), CancellationToken.None);
        Assert.Equal(1, result.Merged);
        Assert.Empty(result.LeftInTopdesk);

        await using var db = await p.DbFactory.CreateDbContextAsync();
        Assert.False(await db.SoftwareProducts.AnyAsync(x => x.Id == twin));
        Assert.False(await db.SoftwareVersions.AnyAsync(v => v.Id == sameVersion));
        var after = await db.SoftwareVersions.SingleAsync(v => v.Id == kept.Id);
        Assert.Equal(kept.TopdeskAssetId, after.TopdeskAssetId);
        Assert.Null(after.GridHash);
        Assert.Contains("Intune", after.SourcesCsv.Split(','));
        Assert.True(await db.DeviceSoftware.AnyAsync(s => s.DeviceId == device && s.VersionId == kept.Id));
        Assert.Equal(product.Id, (await db.SoftwareVersions.SingleAsync(v => v.Id == ownVersion)).ProductId);

        // Nothing left to merge: the next run changes nothing.
        Assert.Equal(0, (await ProductCatalog.MergeSameNamedAsync(db, CancellationToken.None)).Merged);
    }

    [Theory]
    [InlineData("TE-SYSTEMS GmbH", "TE-SYSTEMS")]
    [InlineData("The Wireshark developer community, https://www.wireshark.org", "Wireshark")]
    public async Task Products_whose_publisher_is_spelled_differently_become_one_and_the_run_names_the_asset_left_over(string longName, string shortName)
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        // Two products as earlier versions stored them, each with its own asset for the same version, on two devices.
        var now = DateTimeOffset.UtcNow;
        var devices = await p.QueryAsync(db => db.Devices.Where(d => d.TopdeskReadAt != null && !d.TopdeskArchived).OrderBy(d => d.Id).Select(d => d.Id).Take(2).ToListAsync());
        Guid older = Guid.CreateVersion7(), newer = Guid.CreateVersion7(), olderVersion = Guid.CreateVersion7(), newerVersion = Guid.CreateVersion7();
        var kept = await p.Topdesk.CreateAssetAsync(FakeTopdeskClient.SoftwareTemplateId, "XCAPI 3.6.1", new Dictionary<string, string?>(), CancellationToken.None);
        var left = await p.Topdesk.CreateAssetAsync(FakeTopdeskClient.SoftwareTemplateId, "XCAPI 3.6.1 (2)", new Dictionary<string, string?>(), CancellationToken.None);
        await p.QueryAsync(db =>
        {
            db.SoftwareProducts.AddRange(
                new SoftwareProductEntity { Id = older, ProductKey = $"name:{longName.ToLowerInvariant()}|xcapi", DisplayName = "XCAPI", Publisher = longName, CreatedAt = now.AddDays(-2) },
                new SoftwareProductEntity { Id = newer, ProductKey = $"name:{shortName.ToLowerInvariant()}|xcapi", DisplayName = "XCAPI", Publisher = shortName, CreatedAt = now.AddDays(-1) });
            db.SoftwareVersions.AddRange(
                new SoftwareVersionEntity { Id = olderVersion, ProductId = older, Version = "3.6.1", SourcesCsv = "PushAgent", TopdeskAssetId = kept, CreatedAt = now },
                new SoftwareVersionEntity { Id = newerVersion, ProductId = newer, Version = "3.6.1", SourcesCsv = "CrowdStrike", TopdeskAssetId = left, CreatedAt = now });
            db.DeviceSoftware.AddRange(
                new DeviceSoftwareEntity { DeviceId = devices[0], VersionId = olderVersion, Source = "PushAgent", LastSeenAt = now },
                new DeviceSoftwareEntity { DeviceId = devices[1], VersionId = newerVersion, Source = "CrowdStrike", LastSeenAt = now });
            return db.SaveChangesAsync();
        });

        var run = await p.RunAsync();

        Assert.Equal(older, (await p.QueryAsync(db => db.SoftwareProducts.SingleAsync(x => x.DisplayName == "XCAPI"))).Id);
        var version = await p.QueryAsync(db => db.SoftwareVersions.SingleAsync(v => v.ProductId == older));
        Assert.Equal((olderVersion, kept), (version.Id, version.TopdeskAssetId));
        Assert.Contains($"XCAPI 3.6.1 ({left})", run.Summary);
        Assert.NotNull(await p.Topdesk.GetAssetAsync(left, CancellationToken.None));   // left alone in TOPdesk

        // The key of a report with the short name finds the product that was stored with the long one.
        var index = ProductCatalog.Index(await p.QueryAsync(db => db.SoftwareProducts.AsNoTracking().ToListAsync()));
        Assert.True(ProductCatalog.TryFind(index, SoftwareNormalizer.Product(new TopFeed.Core.Model.SoftwareItem("XCAPI", "3.7", shortName), new SoftwareRules()), out var found));
        Assert.Equal(older, found.Id);
    }

    [Fact]
    public async Task Versions_that_differ_only_in_zeros_at_the_end_become_one_and_the_run_names_the_asset_left_over()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        // One product as earlier versions stored it: three spellings of 5.0.1, two with an asset of their own, and 5.0.10.
        var now = DateTimeOffset.UtcNow;
        var devices = await p.QueryAsync(db => db.Devices.Where(d => d.TopdeskReadAt != null && !d.TopdeskArchived).OrderBy(d => d.Id).Select(d => d.Id).Take(3).ToListAsync());
        Guid product = Guid.CreateVersion7(), few = Guid.CreateVersion7(), many = Guid.CreateVersion7(), plain = Guid.CreateVersion7(), other = Guid.CreateVersion7();
        var left = await p.Topdesk.CreateAssetAsync(FakeTopdeskClient.SoftwareTemplateId, "Contoso Capture 5.0.1.0", new Dictionary<string, string?>(), CancellationToken.None);
        var kept = await p.Topdesk.CreateAssetAsync(FakeTopdeskClient.SoftwareTemplateId, "Contoso Capture 5.0.1", new Dictionary<string, string?>(), CancellationToken.None);
        await p.QueryAsync(db =>
        {
            db.SoftwareProducts.Add(new SoftwareProductEntity { Id = product, ProductKey = "name:contoso|contoso capture", DisplayName = "Contoso Capture", Publisher = "Contoso", CreatedAt = now.AddDays(-9) });
            db.SoftwareVersions.AddRange(
                new SoftwareVersionEntity { Id = few, ProductId = product, Version = "5.0.1.0", SourcesCsv = "Intune", TopdeskAssetId = left, InstallCount = 1, CreatedAt = now.AddDays(-9) },
                new SoftwareVersionEntity { Id = many, ProductId = product, Version = "5.0.1", SourcesCsv = "PushAgent", TopdeskAssetId = kept, InstallCount = 2, CreatedAt = now.AddDays(-8) },
                new SoftwareVersionEntity { Id = plain, ProductId = product, Version = "5.0.1.0.0", SourcesCsv = "CrowdStrike", InstallCount = 9, CreatedAt = now.AddDays(-9) },
                new SoftwareVersionEntity { Id = other, ProductId = product, Version = "5.0.10", SourcesCsv = "Intune", InstallCount = 1, CreatedAt = now });
            db.DeviceSoftware.AddRange(
                // The first device has it in two spellings, and the one that stays is the one not reported any more.
                new DeviceSoftwareEntity { DeviceId = devices[0], VersionId = many, Source = "PushAgent", LastSeenAt = now, FirstReportedAt = now.AddDays(-2), MissingSince = now.AddDays(-1), MissingCount = 1 },
                new DeviceSoftwareEntity { DeviceId = devices[0], VersionId = few, Source = "Intune", LastSeenAt = now, FirstReportedAt = now.AddDays(-5) },
                new DeviceSoftwareEntity { DeviceId = devices[1], VersionId = plain, Source = "CrowdStrike", LastSeenAt = now, FirstReportedAt = now.AddDays(-4) },
                new DeviceSoftwareEntity { DeviceId = devices[2], VersionId = other, Source = "Intune", LastSeenAt = now, FirstReportedAt = now });
            return db.SaveChangesAsync();
        });

        // Until the merge, a report finds the one that stays.
        Assert.Equal(many, ProductCatalog.ByVersion(await p.QueryAsync(db => db.SoftwareVersions.AsNoTracking().ToListAsync()))[(product, "5.0.1")].Id);
        await using (var db = await p.DbFactory.CreateDbContextAsync())
        {
            var result = await ProductCatalog.MergeSameVersionsAsync(db, CancellationToken.None);
            Assert.Equal(2, result.Merged);
            Assert.Equal([$"Contoso Capture 5.0.1.0 ({left})"], result.LeftInTopdesk);
        }

        var versions = await p.QueryAsync(db => db.SoftwareVersions.Where(v => v.ProductId == product).OrderBy(v => v.Version).ToListAsync());
        Assert.Equal([(many, "5.0.1", kept), (other, "5.0.10", null)], versions.Select(v => (v.Id, v.Version, v.TopdeskAssetId)));
        Assert.Equal(["CrowdStrike", "Intune", "PushAgent"], versions[0].SourcesCsv.Split(',').Order());
        var rows = await p.QueryAsync(db => db.DeviceSoftware.Where(s => s.VersionId == many).OrderBy(s => s.DeviceId).ToListAsync());
        Assert.Equal([devices[0], devices[1]], rows.Select(r => r.DeviceId));
        Assert.Equal(("PushAgent", "Intune", null, 0), (rows[0].Source, rows[0].OtherSources, rows[0].MissingSince, rows[0].MissingCount));
        Assert.Equal(now.AddDays(-5), rows[0].FirstReportedAt, TimeSpan.FromSeconds(1));
        Assert.NotNull(await p.Topdesk.GetAssetAsync(left, CancellationToken.None));   // left alone in TOPdesk
        await using (var db = await p.DbFactory.CreateDbContextAsync()) Assert.Equal(0, (await ProductCatalog.MergeSameVersionsAsync(db, CancellationToken.None)).Merged);
    }

    [Fact]
    public async Task A_run_merges_spellings_of_a_version_and_reports_do_not_bring_the_other_one_back()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        // A version the demo sources report, stored once more with a zero at the end, with an asset of its own.
        var stored = await p.QueryAsync(db => db.SoftwareVersions.AsNoTracking().Where(v => v.TopdeskAssetId != null && v.InstallCount > 1 && v.Version.Contains(".")).OrderBy(v => v.Id).FirstAsync());
        var extra = await p.Topdesk.CreateAssetAsync(FakeTopdeskClient.SoftwareTemplateId, "With a zero more", new Dictionary<string, string?>(), CancellationToken.None);
        await p.QueryAsync(db =>
        {
            db.SoftwareVersions.Add(new SoftwareVersionEntity { Id = Guid.CreateVersion7(), ProductId = stored.ProductId, Version = stored.Version + ".0", TopdeskAssetId = extra, SourcesCsv = "Intune", CreatedAt = DateTimeOffset.UtcNow });
            return db.SaveChangesAsync();
        });
        await p.QueryAsync(db => db.Devices.ExecuteUpdateAsync(s => s.SetProperty(d => d.Dirty, true)));

        var run = await p.RunAsync();

        Assert.Contains("1 version(s) merged that differed only in zeros at the end", run.Summary);
        Assert.Contains($"{stored.Version}.0 ({extra})", run.Summary);
        var after = await p.QueryAsync(db => db.SoftwareVersions.Where(v => v.ProductId == stored.ProductId).ToListAsync());
        Assert.Equal(stored.InstallCount, Assert.Single(after, v => SoftwareNormalizer.VersionKey(v.Version) == SoftwareNormalizer.VersionKey(stored.Version)).InstallCount);

        // Stored with the zero, reported without it: it stays as it is and gets the reports.
        await p.QueryAsync(db => db.SoftwareVersions.Where(v => v.Id == stored.Id).ExecuteUpdateAsync(s => s.SetProperty(v => v.Version, stored.Version + ".0")));
        await p.QueryAsync(db => db.Devices.ExecuteUpdateAsync(s => s.SetProperty(d => d.Dirty, true)));
        run = await p.RunAsync();
        Assert.DoesNotContain("zeros at the end", run.Summary);
        var same = await p.QueryAsync(db => db.SoftwareVersions.SingleAsync(v => v.Id == stored.Id));
        Assert.Equal((stored.Version + ".0", stored.InstallCount, stored.TopdeskAssetId), (same.Version, same.InstallCount, same.TopdeskAssetId));
        Assert.False(await p.QueryAsync(db => db.SoftwareVersions.AnyAsync(v => v.ProductId == stored.ProductId && v.Version == stored.Version)));
    }

    [Fact]
    public async Task The_years_of_a_program_become_versions_of_it_and_one_that_is_not_tracked_stays_apart()
    {
        await using var p = await Pipeline.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        Guid plain = Guid.CreateVersion7(), y2024 = Guid.CreateVersion7(), y2025 = Guid.CreateVersion7(), untracked = Guid.CreateVersion7(), cad = Guid.CreateVersion7();
        var rules = new SoftwareRules();
        await p.QueryAsync(db =>
        {
            SoftwareProductEntity Product(Guid id, string name, string publisher, bool excluded = false) => new()
                { Id = id, ProductKey = $"name:{publisher.ToLowerInvariant()}|{name.ToLowerInvariant()}", DisplayName = name, Publisher = publisher, Excluded = excluded, CreatedAt = now };
            db.SoftwareProducts.AddRange(Product(plain, "Contoplan", "Contoplan GmbH"), Product(y2024, "Contoplan 2024", "CONTOPLAN GmbH"), Product(y2025, "Contoplan 2025", "CONTOPLAN GmbH"),
                Product(untracked, "Contoplan 2023", "CONTOPLAN GmbH", excluded: true), Product(cad, "Contoso CAD 2025", "Contoso"));
            SoftwareVersionEntity Version(Guid product, string version) => new() { Id = Guid.CreateVersion7(), ProductId = product, Version = version, SourcesCsv = "Intune", CreatedAt = now };
            db.SoftwareVersions.AddRange(Version(plain, "2025.1.0"), Version(y2024, "2024.0.3"), Version(y2025, "2025.1.0.0"), Version(untracked, "2023.1"), Version(cad, "25.0"));
            return db.SaveChangesAsync();
        });
        await using (var db = await p.DbFactory.CreateDbContextAsync())
        {
            Assert.Equal(2, await ProductCatalog.ApplyYearRuleAsync(db, rules, CancellationToken.None));
            Assert.Equal(2, (await ProductCatalog.MergeSameNamedAsync(db, CancellationToken.None)).Merged);
            db.ReleaseSaved();
            Assert.Equal(1, (await ProductCatalog.MergeSameVersionsAsync(db, CancellationToken.None)).Merged);
            Assert.Equal(0, await ProductCatalog.ApplyYearRuleAsync(db, rules, CancellationToken.None));
        }

        var products = await p.QueryAsync(db => db.SoftwareProducts.AsNoTracking().Where(x => x.DisplayName.StartsWith("Contoplan") || x.Id == cad).ToListAsync());
        Assert.Equal(["Contoplan", "Contoplan 2023", "Contoso CAD 2025"], products.Select(x => x.DisplayName).Order());
        var contoplan = products.Single(x => x.DisplayName == "Contoplan").Id;
        Assert.Equal(2, await p.QueryAsync(db => db.SoftwareVersions.CountAsync(v => v.ProductId == contoplan)));

        // Each report finds its product again, and the one that is not tracked keeps its name.
        var index = ProductCatalog.Index(products);
        Guid Find(string name, string version, string publisher = "CONTOPLAN GmbH")
        {
            var reported = SoftwareNormalizer.Product(new TopFeed.Core.Model.SoftwareItem(name, version, publisher), rules);
            Assert.True(ProductCatalog.TryFind(index, reported, out var found));
            using var db = p.DbFactory.CreateDbContext();
            ProductCatalog.Refresh(db, found, reported);
            return found.Id;
        }
        Assert.Equal(contoplan, Find("Contoplan", "2025.1.0"));
        Assert.Equal(contoplan, Find("Contoplan 2024", "2024.0.3"));
        Assert.Equal(contoplan, Find("Contoplan 2025", "2025.1.0"));
        Assert.Equal(untracked, Find("Contoplan 2023", "2023.1"));
        Assert.Equal(cad, Find("Contoso CAD 2025", "25.0", "Contoso"));
        Assert.Equal("Contoplan 2023", products.Single(x => x.Id == untracked).DisplayName);
    }

    [Fact]
    public async Task Stored_products_get_the_publisher_of_the_current_rules_and_are_merged()
    {
        await using var p = await Pipeline.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        // One known by its MSI key, one by its Store key, one by its name: only the rules can bring them together.
        await p.QueryAsync(db =>
        {
            db.SoftwareProducts.AddRange(
                new SoftwareProductEntity { Id = Guid.CreateVersion7(), ProductKey = "msi:a", DisplayName = "Zoom Video Call", Publisher = "Zoom Video Communications, Inc.", CreatedAt = now.AddDays(-3) },
                new SoftwareProductEntity { Id = Guid.CreateVersion7(), ProductKey = "appx:b", DisplayName = "Zoom Video Call", Publisher = "Zoom Communications, Inc.", CreatedAt = now.AddDays(-2) },
                new SoftwareProductEntity { Id = Guid.CreateVersion7(), ProductKey = "name:zoom|zoom video call", DisplayName = "Zoom Video Call", Publisher = "Zoom", CreatedAt = now.AddDays(-1) },
                new SoftwareProductEntity { Id = Guid.CreateVersion7(), ProductKey = "msi:c", DisplayName = "Zero Install", Publisher = "0install-win", CreatedAt = now },
                new SoftwareProductEntity { Id = Guid.CreateVersion7(), ProductKey = "msi:d", DisplayName = "Zero Install", Publisher = "Bastian Eicher", CreatedAt = now },
                new SoftwareProductEntity { Id = Guid.CreateVersion7(), ProductKey = "name:x|nginx", DisplayName = "nginx", Publisher = "Jan Mojzis <jan@debian.org>", CreatedAt = now },
                new SoftwareProductEntity { Id = Guid.CreateVersion7(), ProductKey = "name:y|chain", DisplayName = "Chain", Publisher = "First", CreatedAt = now });
            return db.SaveChangesAsync();
        });
        var rules = new RulesConfig
        {
            // The last two build on each other: a product must not go back and forth between them.
            PublisherAliases = new(StringComparer.OrdinalIgnoreCase) { ["0install-win"] = "Bastian Eicher", ["First"] = "Second", ["Second"] = "First" },
        }.ToSoftwareRules();

        await using (var db = await p.DbFactory.CreateDbContextAsync())
        {
            await ProductCatalog.ApplyPublisherRulesAsync(db, rules, CancellationToken.None);
            Assert.Equal(3, (await ProductCatalog.MergeSameNamedAsync(db, CancellationToken.None)).Merged);
            Assert.Equal(0, await ProductCatalog.ApplyPublisherRulesAsync(db, rules, CancellationToken.None));
        }

        var stored = await p.QueryAsync(db => db.SoftwareProducts.OrderBy(x => x.DisplayName).Select(x => new { x.DisplayName, x.Publisher }).ToListAsync());
        Assert.Equal([("Chain", "First"), ("nginx", "Debian"), ("Zero Install", "Bastian Eicher"), ("Zoom Video Call", "Zoom")],
            stored.Select(x => (x.DisplayName, x.Publisher!)).OrderBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Names_with_and_without_the_trademark_sign_and_a_missing_publisher_become_one_product()
    {
        await using var p = await Pipeline.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        // As a real catalog had them. The last ones: a name two publishers have says nothing about one without a publisher.
        (string Name, string? Publisher)[] rows =
        [
            ("SplashtopR Streamer", "Splashtop Inc."), ("Splashtop® Streamer", null), ("Splashtop® Streamer", "Splashtop Inc."), ("Splashtop Streamer", "Splashtop"),
            ("Splashtop Streamer", "Splashtop Inc."), ("Splashtop Gateway", "Splashtop Inc."), ("Splashtop Gateway", "Splashtop Inc,"),
            ("Splashtop On-Prem", "Splashtop Inc."), ("Splashtop® On-Prem", "Splashtop Inc."), ("Splashtop® App", "Splashtop Inc."),
            ("Client", "One"), ("Client", "Two"), ("Client", null),
        ];
        await p.QueryAsync(db =>
        {
            db.SoftwareProducts.AddRange(rows.Select((r, i) => new SoftwareProductEntity
            {
                Id = Guid.CreateVersion7(), ProductKey = $"msi:{i}", DisplayName = r.Name, Publisher = r.Publisher, CreatedAt = now.AddDays(i - rows.Length),
            }));
            return db.SaveChangesAsync();
        });

        await using (var db = await p.DbFactory.CreateDbContextAsync())
        {
            Assert.Equal(6, (await ProductCatalog.MergeSameNamedAsync(db, CancellationToken.None)).Merged);
            Assert.Equal(0, (await ProductCatalog.MergeSameNamedAsync(db, CancellationToken.None)).Merged);
        }

        // The garbled name does not win, although it is the oldest; the one that stays gets the publisher it had not.
        var stored = await p.QueryAsync(db => db.SoftwareProducts.AsNoTracking().ToListAsync());
        Assert.Equal(["Client/", "Client/One", "Client/Two", "Splashtop Gateway/Splashtop Inc.", "Splashtop On-Prem/Splashtop Inc.", "Splashtop® App/Splashtop Inc.", "Splashtop® Streamer/Splashtop Inc."],
            stored.Select(x => $"{x.DisplayName}/{x.Publisher}").Order(StringComparer.Ordinal));

        // Every spelling finds it from now on, so no run creates one of them again.
        var index = ProductCatalog.Index(stored);
        foreach (var (name, publisher) in rows)
        {
            Assert.True(ProductCatalog.TryFind(index, SoftwareNormalizer.Product(new TopFeed.Core.Model.SoftwareItem(name, "1.0", publisher), new SoftwareRules()), out var found), $"{name}/{publisher}");
            Assert.True(SoftwareNormalizer.Titles.Equals(name, found.DisplayName));
            if (name == "Client") Assert.Equal(publisher, found.Publisher);
        }
    }

    [Fact]
    public async Task Devices_that_report_a_product_under_several_spellings_share_one_product_and_the_runs_settle()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        // Four agents, each with its own spelling, the garbled one first.
        await ReportAsync(p, [("SplashtopR Streamer", "Splashtop Inc.", null), ("Splashtop® Streamer", null, null), ("Splashtop Streamer", "Splashtop", null), ("Splashtop Streamer", "Splashtop Inc,", "{B7C5EA94-B96A-41F5-BE95-25D78B486678}")]);
        // Which device comes first, and with it the spelling that is kept, is open; the garbled one never is.
        await SettlesAsOneAsync(p, "Splashtop", "^[^ ;]+ Splashtop®? Streamer/Splashtop( Inc[.,])? on 4$");
    }

    [Fact]
    public async Task Devices_that_report_a_product_with_and_without_the_publisher_in_its_name_share_one_product_and_the_runs_settle()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        await ReportAsync(p, [("Horizon Client", "VMware", null), ("VMware Horizon Client", "VMware, Inc.", "{11111111-2222-3333-4444-555555555555}"), ("VMware Horizon Client", "VMware", null), ("Horizon Client", "VMware, Inc.", null)]);
        await SettlesAsOneAsync(p, "Horizon Client", "^[^ ;]+ (VMware )?Horizon Client/VMware(, Inc.)? on 4$");
    }

    /// <summary>One agent per entry, each on a device of its own, that reports only this product.</summary>
    private static async Task ReportAsync(Pipeline p, (string Name, string? Publisher, string? UpgradeCode)[] spellings)
    {
        var serials = await p.QueryAsync(db => db.SourceRecords.Where(r => r.Source == "Intune" && r.DeviceId != null && r.MatchOutcome == "Linked" && r.MatchMethod == "Serial" && r.Serial != null).Select(r => r.Serial!).ToListAsync());
        var devices = FakeFleet.Default.Devices.Where(d => d is { InTopdesk: true, Serial: not null, Kind: FakeKind.Notebook } && serials.Contains(d.Serial)).Take(spellings.Length).ToList();
        Assert.Equal(spellings.Length, devices.Count);
        await p.QueryAsync(db =>
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var (d, s) in devices.Zip(spellings))
            {
                var payload = new PushPayload
                {
                    AgentId = Guid.NewGuid(), AgentVersion = "1.8.1", CollectedAt = now, Hostname = d.Hostname, SerialNumber = d.Serial, SmbiosUuid = d.SmbiosUuid, Manufacturer = d.Manufacturer, Model = d.Model,
                    SoftwareInventoryComplete = true, Software = [new PushSoftware(s.Name, "3.7.2.0", s.Publisher, "machine", s.UpgradeCode, null, null)],
                };
                db.IngestQueue.Add(new IngestQueueEntity { Id = Guid.CreateVersion7(), AgentId = payload.AgentId.ToString(), CollectedAt = now, ReceivedAt = now, PayloadJson = Json.Write(payload) });
            }
            return db.SaveChangesAsync();
        });
    }

    /// <summary>The products whose name contains a text are one at once, with one software asset, and further runs change and write nothing.</summary>
    private static async Task SettlesAsOneAsync(Pipeline p, string name, string expected)
    {
        async Task<string> StateAsync() => string.Join("; ", await p.QueryAsync(db => db.SoftwareProducts.AsNoTracking().Where(x => x.DisplayName.Contains(name)).OrderBy(x => x.Id)
            .Select(x => x.Id + " " + x.DisplayName + "/" + x.Publisher + " on " + db.DeviceSoftware.Count(s => db.SoftwareVersions.Any(v => v.Id == s.VersionId && v.ProductId == x.Id))).ToListAsync()));
        int Assets() => p.Topdesk.Writes.Count(w => w.Kind == "create" && w.Payload.Values.Any(v => v?.Contains(name, StringComparison.Ordinal) == true));

        await p.RunAsync();
        // One product and one software asset at once, not two that a later run would have to merge.
        var state = await StateAsync();
        Assert.Matches(expected, state);
        Assert.Equal(1, Assets());

        await p.RunAsync();
        var settled = await StateAsync();
        var writes = p.Topdesk.Writes.Count;
        for (var i = 0; i < 2; i++)
        {
            await p.QueryAsync(db => db.Devices.ExecuteUpdateAsync(s => s.SetProperty(d => d.Dirty, true)));   // every device is merged again
            Assert.DoesNotContain("merged into", (await p.RunAsync()).Summary);
            Assert.Equal(settled, await StateAsync());
        }
        Assert.Equal(1, Assets());
        Assert.Equal(writes, p.Topdesk.Writes.Count);
    }

    [Fact]
    public async Task Stored_products_that_differ_in_the_publisher_in_front_of_the_name_become_one()
    {
        await using var p = await Pipeline.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        // Horizon products as Falcon and the agents name them, and one without a publisher.
        (string Name, string? Publisher)[] rows =
        [
            ("Horizon Client", "VMware"), ("VMware Horizon Client", "VMware, Inc."), ("VMware Horizon Client", null), ("VMware Horizon Agent", "VMware"), ("VMware Horizon View", "VMware"),
            ("Omnissa Horizon", "Omnissa"), ("Omnissa Horizon Client", "Omnissa, LLC"), ("Serial COM Redirection for VMware Horizon", "VMware"),
            ("Contoso Client", "Contoso"), ("Client", null),
        ];
        await p.QueryAsync(db =>
        {
            db.SoftwareProducts.AddRange(rows.Select((r, i) => new SoftwareProductEntity
            {
                Id = Guid.CreateVersion7(), ProductKey = $"msi:{i}", DisplayName = r.Name, Publisher = r.Publisher, CreatedAt = now.AddDays(i - rows.Length),
            }));
            return db.SaveChangesAsync();
        });

        await using (var db = await p.DbFactory.CreateDbContextAsync())
        {
            Assert.Equal(2, (await ProductCatalog.MergeSameNamedAsync(db, CancellationToken.None)).Merged);
            Assert.Equal(0, (await ProductCatalog.MergeSameNamedAsync(db, CancellationToken.None)).Merged);
        }

        var stored = await p.QueryAsync(db => db.SoftwareProducts.AsNoTracking().ToListAsync());
        Assert.Equal(rows.Where(r => r.Name != "VMware Horizon Client").Select(r => $"{r.Name}/{r.Publisher}").Order(StringComparer.Ordinal), stored.Select(x => $"{x.DisplayName}/{x.Publisher}").Order(StringComparer.Ordinal));
        var index = ProductCatalog.Index(stored);
        Assert.Equal(stored.Count, index.Products.Count());
        foreach (var (name, publisher) in rows)
        {
            Assert.True(ProductCatalog.TryFind(index, SoftwareNormalizer.Product(new TopFeed.Core.Model.SoftwareItem(name, "1.0", publisher), new SoftwareRules()), out var found), $"{name}/{publisher}");
            Assert.Equal(name == "VMware Horizon Client" ? "Horizon Client" : name, found.DisplayName);
        }
    }

    [Fact]
    public async Task A_name_that_only_looks_the_same_is_once_in_the_catalog_on_the_device_and_in_TOPdesk()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var settings = p.Services.GetRequiredService<SettingsStore>();
        await settings.SetAsync(SettingKeys.TopdeskMapping, await settings.MappingAsync() with { InstalledSoftwareGridFieldId = FakeTopdeskClient.SoftwareGridField }, "test");
        var pc = await SoftwareDatesTests.Computer.CreateAsync(p);
        const string name = "Contoso SQL Server 2025 LocalDB", other = "Contoso SQL Server 2025\u00a0LocalDB";
        TopFeed.Core.Model.SoftwareItem[] fromAgent = [new(name + " ", "17.0.1.2", "Contoso", UpgradeCode: "{AAAAAAAA-1111-2222-3333-444444444444}")], fromIntune = [new(other, "17.0.1.2", "Contoso")];
        async Task OnceAsync()
        {
            Assert.Equal(name, Assert.Single(await p.QueryAsync(db => db.SoftwareProducts.Where(x => x.DisplayName.Contains("LocalDB")).Select(x => x.DisplayName).ToListAsync())));
            var installed = await pc.OnlyAsync(name);
            Assert.Equal(("17.0.1.2", "PushAgent", "Intune"), (installed.Version, installed.Row.Source, installed.Row.OtherSources));
            var asset = await p.QueryAsync(db => db.Devices.Where(d => d.Id == pc.Id).Select(d => d.TopdeskAssetId).SingleAsync());
            var row = Assert.Single(p.Topdesk.GetGrid(asset, FakeTopdeskClient.SoftwareGridField), r => r["product"]!.Contains("LocalDB"));
            Assert.Equal((name, "Push agent"), (row["product"], row["source"]));
        }
        await pc.ReportAsync(fromAgent, fromIntune);
        await OnceAsync();

        // As the version before left it: a second product, here the older one, with a software asset of its own.
        await p.QueryAsync(async db =>
        {
            var product = new SoftwareProductEntity { Id = Guid.CreateVersion7(), ProductKey = "name:contoso|sql server 2025\u00a0localdb", DisplayName = other, Publisher = "Contoso", CreatedAt = DateTimeOffset.UtcNow.AddDays(-9) };
            var version = new SoftwareVersionEntity { Id = Guid.CreateVersion7(), ProductId = product.Id, Version = "17.0.1.2", SourcesCsv = "Intune", CreatedAt = product.CreatedAt, TopdeskAssetId = "left-over" };
            db.AddRange(product, version, new DeviceSoftwareEntity { DeviceId = pc.Id, VersionId = version.Id, Source = "Intune", LastSeenAt = DateTimeOffset.UtcNow, FirstReportedAt = product.CreatedAt });
            return await db.SaveChangesAsync();
        });
        await pc.ReportAsync(fromAgent, fromIntune);
        await OnceAsync();
        Assert.Contains("left over from the merge", await p.QueryAsync(db => db.SyncRuns.OrderByDescending(r => r.StartedAt).Select(r => r.Summary).FirstAsync()));
    }

    [Fact]
    public void A_product_name_of_ones_own_keeps_two_programs_apart()
    {
        // Two programs of Microsoft; the catalog holds them as the first one, with its MSI key.
        var stored = new SoftwareProductEntity { Id = Guid.CreateVersion7(), ProductKey = "msi:a", DisplayName = "Remote Desktop", Publisher = "Microsoft" };
        var index = ProductCatalog.Index([stored]);
        TopFeed.Core.Model.SoftwareItem store = new("Microsoft Remote Desktop", "10.2", "Microsoft Corporation", PackageFamilyName: "Microsoft.RemoteDesktop_8wekyb3d8bbwe"), msi = new("Remote Desktop", "1.2", "Microsoft Corporation", UpgradeCode: "{A}");
        Assert.True(ProductCatalog.TryFind(index, SoftwareNormalizer.Product(store, new SoftwareRules()), out _));

        var rules = new RulesConfig { SoftwareAliases = new(StringComparer.OrdinalIgnoreCase) { ["Microsoft Remote Desktop"] = "Remote Desktop (Store)" } }.ToSoftwareRules();
        Assert.False(ProductCatalog.TryFind(index, SoftwareNormalizer.Product(store, rules), out _));
        Assert.True(ProductCatalog.TryFind(index, SoftwareNormalizer.Product(msi, rules), out _));
    }

    [Theory]
    [InlineData("Horizon Client", "VMware Horizon Client")]
    [InlineData("VMware Horizon Client", "Horizon Client")]
    public void A_product_that_gets_its_publisher_in_a_run_is_found_under_the_other_spelling_in_the_same_run(string first, string second)
    {
        static ProductKey Reported(string name) => SoftwareNormalizer.Product(new TopFeed.Core.Model.SoftwareItem(name, "1.0", "VMware"), new SoftwareRules());
        var stored = new SoftwareProductEntity { Id = Guid.CreateVersion7(), ProductKey = "name:|x", DisplayName = first };
        var index = ProductCatalog.Index([stored]);
        Assert.True(ProductCatalog.TryFind(index, Reported(first), out _));
        stored.Publisher = "VMware";   // Refresh
        Assert.True(ProductCatalog.TryFind(index, Reported(second), out var found));
        Assert.Same(stored, found);
    }

    [Fact]
    public void The_version_detail_counts_with_and_without_the_publisher_in_the_name_and_can_be_taken_back()
    {
        // Chosen when these were two products: one choice counts for both spellings.
        var config = new RulesConfig { SoftwareGranularity = new() { ["Horizon Client"] = VersionGranularity.Major, ["VMware Horizon Client"] = VersionGranularity.MajorMinor, ["7-Zip"] = VersionGranularity.Major } };
        var rules = config.ToSoftwareRules();
        Assert.Equal((VersionGranularity.MajorMinor, VersionGranularity.MajorMinor), (rules.GranularityOf("Horizon Client", "VMware"), rules.GranularityOf("VMware Horizon Client", "VMware, Inc.")));
        Assert.Equal(VersionGranularity.Major, new RulesConfig { SoftwareGranularity = new() { ["Horizon Client"] = VersionGranularity.Major } }.ToSoftwareRules().GranularityOf("VMware Horizon Client", "VMware"));

        var changed = config with { SoftwareGranularity = config.WithGranularity("Horizon Client", "VMware", VersionGranularity.Full) };
        Assert.Equal((VersionGranularity.Full, VersionGranularity.Full), (changed.GranularityFor("Horizon Client", "VMware"), changed.GranularityFor("VMware Horizon Client", "VMware")));
        var back = changed with { SoftwareGranularity = changed.WithGranularity("VMware Horizon Client", "VMware", null) };
        Assert.Null(back.GranularityFor("Horizon Client", "VMware"));
        Assert.Equal(VersionGranularity.Major, back.GranularityFor("7-Zip", "7-Zip"));
    }

    [Fact]
    public void A_product_without_a_publisher_is_taken_by_the_first_publisher_that_reports_it()
    {
        static ProductKey Reported(string? publisher) => SoftwareNormalizer.Product(new TopFeed.Core.Model.SoftwareItem("Reader", "1.0", publisher), new SoftwareRules());
        var stored = new SoftwareProductEntity { Id = Guid.CreateVersion7(), ProductKey = "name:|reader", DisplayName = "Reader" };
        var index = ProductCatalog.Index([stored]);
        Assert.True(ProductCatalog.TryFind(index, Reported("Contoso Ltd."), out var found));
        Assert.Same(stored, found);
        stored.Publisher = "Contoso Ltd.";   // Refresh, in the same run
        Assert.True(ProductCatalog.TryFind(index, Reported("Contoso"), out _));
        Assert.True(ProductCatalog.TryFind(index, Reported(null), out _));
        Assert.False(ProductCatalog.TryFind(index, Reported("Fabrikam"), out _));
    }

    [Fact]
    public void The_version_detail_of_a_product_counts_for_every_spelling_of_its_name()
    {
        var rules = new RulesConfig { SoftwareGranularity = new() { ["Splashtop® Streamer"] = VersionGranularity.Major } }.ToSoftwareRules();
        Assert.Equal((VersionGranularity.Major, VersionGranularity.Major, VersionGranularity.Full),
            (rules.GranularityOf("Splashtop Streamer"), rules.GranularityOf("SplashtopR streamer"), rules.GranularityOf("Splashtop® App")));
    }

    [Fact]
    public void The_default_version_detail_of_the_settings_reaches_the_rules()
    {
        Assert.Equal(VersionGranularity.Full, new RulesConfig().ToSoftwareRules().GranularityOf("7-Zip"));
        var rules = new RulesConfig { SoftwareDefaultGranularity = VersionGranularity.Major, SoftwareGranularity = new() { ["7-Zip"] = VersionGranularity.Full } }.ToSoftwareRules();
        Assert.Equal((VersionGranularity.Full, VersionGranularity.Major), (rules.GranularityOf("7-Zip"), rules.GranularityOf("Other")));
    }
}
