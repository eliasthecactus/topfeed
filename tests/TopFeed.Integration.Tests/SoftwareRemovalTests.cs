using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using TopFeed.Infrastructure.Topdesk;

namespace TopFeed.Integration.Tests;

/// <summary>Software assets no device has any more: the unused status at once, and archiving or deleting them.</summary>
[Collection("pipeline")]
public sealed class SoftwareRemovalTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    /// <summary>A software version with its asset in TOPdesk that no device has had for <paramref name="emptyDays"/> days.</summary>
    private static async Task<(Guid Version, string Asset)> UnusedAsync(Pipeline p, string name, int emptyDays, bool? ticked)
    {
        var fields = new Dictionary<string, string?> { ["product"] = name, ["version"] = "1.0" };
        if (ticked is { } t) fields[FakeTopdeskClient.RemovalField] = t ? "true" : "false";
        var asset = await p.Topdesk.CreateAssetAsync(FakeTopdeskClient.SoftwareTemplateId, $"{name} 1.0", fields, None);
        var id = Guid.CreateVersion7();
        await using var db = await p.DbFactory.CreateDbContextAsync();
        var product = new SoftwareProductEntity { Id = Guid.CreateVersion7(), ProductKey = "name:|" + name.ToLowerInvariant(), DisplayName = name, CreatedAt = DateTimeOffset.UtcNow };
        db.SoftwareProducts.Add(product);
        db.SoftwareVersions.Add(new SoftwareVersionEntity
        {
            Id = id, ProductId = product.Id, Version = "1.0", TopdeskAssetId = asset, CreatedAt = DateTimeOffset.UtcNow,
            EmptySince = DateTimeOffset.UtcNow.AddDays(-emptyDays), SourcesCsv = "Intune",
            // A checkbox set means TopFeed created the asset ticked; false: unticked by hand afterwards.
            RemovalMarkField = ticked is null ? null : FakeTopdeskClient.RemovalField,
        });
        await db.SaveChangesAsync();
        return (id, asset);
    }

    private static async Task SetupAsync(Pipeline p, SoftwareRemoval removal, int afterDays = 30, bool onlyMarked = true, string? markField = FakeTopdeskClient.RemovalField)
    {
        var settings = p.Services.GetRequiredService<SettingsStore>();
        await settings.SetAsync(SettingKeys.Rules, await settings.RulesAsync() with
        {
            SoftwareRemoval = removal, SoftwareRemoveAfterDays = afterDays, SoftwareRemoveOnlyMarked = onlyMarked, SoftwareArchiveReasonId = "reason-unused",
        }, "test");
        await settings.SetAsync(SettingKeys.TopdeskMapping, await settings.MappingAsync() with { SoftwareRemovalFieldId = markField ?? "" }, "test");
    }

    private static Task<SoftwareVersionEntity?> VersionAsync(Pipeline p, Guid id) =>
        p.QueryAsync(db => db.SoftwareVersions.AsNoTracking().SingleOrDefaultAsync(v => v.Id == id));

    [Fact]
    public async Task Software_no_device_has_gets_the_unused_status_at_once()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        var (version, asset) = await UnusedAsync(p, "Gone Tool", 0, ticked: null);

        await p.RunAsync();

        Assert.Equal(0, new RulesConfig().SoftwareUnusedAfterDays);
        Assert.Equal("unused", (await VersionAsync(p, version))!.Status);
        Assert.Equal("unused", (await p.Topdesk.GetAssetAsync(asset, None))!.Status);
    }

    [Fact]
    public async Task Ticked_software_is_deleted_after_the_days_and_unticked_software_stays()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        await SetupAsync(p, SoftwareRemoval.Delete, afterDays: 30);
        var old = await UnusedAsync(p, "Old Tool", 31, ticked: true);
        var kept = await UnusedAsync(p, "Kept Tool", 31, ticked: false);
        var recent = await UnusedAsync(p, "Recent Tool", 5, ticked: true);

        await p.RunAsync();

        Assert.Null(await p.Topdesk.GetAssetAsync(old.Asset, None));
        Assert.Null((await VersionAsync(p, old.Version))?.TopdeskAssetId); // the catalog forgets it with its asset
        Assert.NotNull(await p.Topdesk.GetAssetAsync(kept.Asset, None));
        Assert.NotNull(await p.Topdesk.GetAssetAsync(recent.Asset, None));
        // TopFeed never ticks an asset that was unticked by hand.
        Assert.DoesNotContain(p.Topdesk.Writes, w => w.Kind == "update" && w.Target == kept.Asset && w.Payload.ContainsKey(FakeTopdeskClient.RemovalField));
    }

    [Fact]
    public async Task Without_only_marked_every_asset_of_TopFeed_goes_and_without_a_checkbox_nothing_does()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        await SetupAsync(p, SoftwareRemoval.Delete, afterDays: 0, onlyMarked: true, markField: null);
        var a = await UnusedAsync(p, "Tool A", 1, ticked: null);
        await p.RunAsync();
        Assert.NotNull(await p.Topdesk.GetAssetAsync(a.Asset, None));

        await SetupAsync(p, SoftwareRemoval.Delete, afterDays: 0, onlyMarked: false, markField: null);
        await p.RunAsync();
        Assert.Null(await p.Topdesk.GetAssetAsync(a.Asset, None));
    }

    [Fact]
    public async Task Archived_software_comes_out_of_the_archive_when_a_device_has_it_again()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        await SetupAsync(p, SoftwareRemoval.Archive, afterDays: 0);
        var (version, asset) = await UnusedAsync(p, "Seasonal Tool", 1, ticked: true);

        await p.RunAsync();
        Assert.True((await p.Topdesk.GetAssetAsync(asset, None))!.Archived);
        Assert.Equal("archived", (await VersionAsync(p, version))!.Status);
        Assert.Equal("reason-unused", Assert.Single(p.Topdesk.Writes, w => w.Kind == "archive" && w.Target == asset).Payload["reasonId"]);

        // A device reports it again.
        await using (var db = await p.DbFactory.CreateDbContextAsync())
        {
            var inUse = (await p.Services.GetRequiredService<SettingsStore>().RulesAsync()).InUseStatuses;
            var device = (await db.Devices.Where(d => d.TopdeskReadAt != null && !d.TopdeskArchived && !d.IgnoreDynamicSync).ToListAsync())
                .First(d => d.TopdeskStatus is null || inUse.Contains(d.TopdeskStatus, StringComparer.OrdinalIgnoreCase));
            db.DeviceSoftware.Add(new DeviceSoftwareEntity { DeviceId = device.Id, VersionId = version, Source = "PushAgent", LastSeenAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        await p.RunAsync();

        Assert.False((await p.Topdesk.GetAssetAsync(asset, None))!.Archived);
        Assert.Equal("active", (await VersionAsync(p, version))!.Status);
    }

    [Fact]
    public async Task Software_archived_by_hand_comes_out_of_the_archive_while_it_is_installed_and_stays_there_otherwise()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        var installed = await p.QueryAsync(db => db.SoftwareVersions.AsNoTracking()
            .Where(v => v.TopdeskAssetId != null && v.Status == "active" && db.DeviceSoftware.Any(i => i.VersionId == v.Id))
            .OrderBy(v => v.Id).FirstAsync());
        var (unused, unusedAsset) = await UnusedAsync(p, "Retired Tool", 1, ticked: null);
        await p.Topdesk.ArchiveAssetAsync(installed.TopdeskAssetId!, null, None);
        await p.Topdesk.ArchiveAssetAsync(unusedAsset, null, None);

        await p.RunAsync();

        // Still installed: out of the archive, and its device list is written again.
        Assert.False((await p.Topdesk.GetAssetAsync(installed.TopdeskAssetId!, None))!.Archived);
        Assert.Equal("active", (await VersionAsync(p, installed.Id))!.Status);
        // Installed nowhere: it stays archived, and no status is written to it.
        Assert.True((await p.Topdesk.GetAssetAsync(unusedAsset, None))!.Archived);
        Assert.Equal("archived", (await VersionAsync(p, unused))!.Status);
        Assert.DoesNotContain(p.Topdesk.Writes, w => w.Target == unusedAsset && w.Kind is not ("archive" or "create"));
    }

    [Fact]
    public async Task New_assets_are_ticked_and_assets_of_before_are_ticked_once()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        var before = await p.QueryAsync(db => db.SoftwareVersions.AsNoTracking().Where(v => v.TopdeskAssetId != null && !v.Adopted).Select(v => v.TopdeskAssetId!).ToListAsync());
        Assert.NotEmpty(before);
        // The demo TOPdesk has Google Chrome by "Google LLC", made by hand: used although the catalog says "Google", never ticked.
        var found = Assert.Single(await p.QueryAsync(db => db.SoftwareVersions.AsNoTracking().Where(v => v.Adopted).Select(v => v.TopdeskAssetId!).ToListAsync()));

        await SetupAsync(p, SoftwareRemoval.Never);
        await p.RunAsync();
        foreach (var id in before)
            Assert.Equal("true", (await p.Topdesk.GetAssetAsync(id, None))!.Fields.GetValueOrDefault(FakeTopdeskClient.RemovalField));
        Assert.All(await p.QueryAsync(db => db.SoftwareVersions.AsNoTracking().Where(v => v.TopdeskAssetId != null && !v.Adopted).ToListAsync()),
            v => Assert.Equal(FakeTopdeskClient.RemovalField, v.RemovalMarkField));
        Assert.NotEqual("true", (await p.Topdesk.GetAssetAsync(found, None))!.Fields.GetValueOrDefault(FakeTopdeskClient.RemovalField));

        // Unticked by hand: it stays unticked.
        await p.Topdesk.UpdateAssetAsync(before[0], new Dictionary<string, string?> { [FakeTopdeskClient.RemovalField] = "false" }, None);
        var writes = p.Topdesk.Writes.Count;
        await p.RunAsync();
        Assert.Equal("false", (await p.Topdesk.GetAssetAsync(before[0], None))!.Fields.GetValueOrDefault(FakeTopdeskClient.RemovalField));
        Assert.DoesNotContain(p.Topdesk.Writes.Skip(writes), w => w.Payload.ContainsKey(FakeTopdeskClient.RemovalField));
    }

    [Fact]
    public async Task Many_removals_at_once_wait_for_a_review()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        await SetupAsync(p, SoftwareRemoval.Delete, afterDays: 30);
        var many = new List<string>();
        for (var i = 0; i < 12; i++) many.Add((await UnusedAsync(p, $"Old Tool {i}", 60, ticked: true)).Asset);

        Assert.Equal("partial", (await p.Orchestrator.RunAsync("manual")).Status); // writes paused

        foreach (var id in many) Assert.NotNull(await p.Topdesk.GetAssetAsync(id, None));
        var review = await p.Services.GetRequiredService<SettingsStore>().GetAsync<WriteReview>(WriteReview.Setting, None);
        Assert.NotNull(review.Key);
        Assert.Contains("12 software assets would be archived or deleted", review.Summary);
        Assert.Equal(12, review.SoftwareRemovals);
    }
}
