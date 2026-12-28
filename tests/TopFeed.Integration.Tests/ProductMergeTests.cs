using Microsoft.EntityFrameworkCore;
using TopFeed.Core.Software;
using TopFeed.Infrastructure;
using TopFeed.Infrastructure.Fake;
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

    [Fact]
    public async Task Products_whose_publisher_differs_in_the_legal_form_become_one_and_the_run_names_the_asset_left_over()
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
                new SoftwareProductEntity { Id = older, ProductKey = "name:te-systems gmbh|xcapi", DisplayName = "XCAPI", Publisher = "TE-SYSTEMS GmbH", CreatedAt = now.AddDays(-2) },
                new SoftwareProductEntity { Id = newer, ProductKey = "name:te-systems|xcapi", DisplayName = "XCAPI", Publisher = "TE-SYSTEMS", CreatedAt = now.AddDays(-1) });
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

        // The key of a report without the legal form finds the product that was stored with it.
        var index = ProductCatalog.Index(await p.QueryAsync(db => db.SoftwareProducts.AsNoTracking().ToListAsync()));
        Assert.True(ProductCatalog.TryFind(index, SoftwareNormalizer.Product(new TopFeed.Core.Model.SoftwareItem("XCAPI", "3.7", "TE-SYSTEMS"), new SoftwareRules()), out var found));
        Assert.Equal(older, found.Id);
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
        (string Name, string? Publisher, string? UpgradeCode)[] spellings =
            [("SplashtopR Streamer", "Splashtop Inc.", null), ("Splashtop® Streamer", null, null), ("Splashtop Streamer", "Splashtop", null), ("Splashtop Streamer", "Splashtop Inc,", "{B7C5EA94-B96A-41F5-BE95-25D78B486678}")];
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
        async Task<string> StateAsync() => string.Join("; ", await p.QueryAsync(db => db.SoftwareProducts.AsNoTracking().Where(x => x.DisplayName.StartsWith("Splashtop")).OrderBy(x => x.Id)
            .Select(x => x.Id + " " + x.DisplayName + "/" + x.Publisher + " on " + db.DeviceSoftware.Count(s => db.SoftwareVersions.Any(v => v.Id == s.VersionId && v.ProductId == x.Id))).ToListAsync()));
        int Assets() => p.Topdesk.Writes.Count(w => w.Kind == "create" && w.Payload.Values.Any(v => v?.StartsWith("Splashtop", StringComparison.Ordinal) == true));

        await p.RunAsync();
        // One product and one software asset at once, not two that a later run would have to merge.
        var state = await StateAsync();
        // Which device comes first, and with it the spelling that is kept, is open; the garbled one never is.
        Assert.Matches("^[^ ;]+ Splashtop®? Streamer/Splashtop( Inc[.,])? on 4$", state);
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
