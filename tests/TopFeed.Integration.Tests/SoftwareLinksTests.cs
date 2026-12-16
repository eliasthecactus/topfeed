using TopFeed.Infrastructure.Sync;
using TopFeed.Infrastructure.Topdesk;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace TopFeed.Integration.Tests;

/// <summary>The optional TOPdesk links between a software asset and the devices that have it.</summary>
[Collection("pipeline")]
public sealed class SoftwareLinksTests
{
    private const string Type = FakeTopdeskClient.InstalledOnLinkType;

    private static async Task ChooseAsync(Pipeline p, string linkType)
    {
        var settings = p.Services.GetRequiredService<SettingsStore>();
        await settings.SetAsync(SettingKeys.TopdeskMapping, await settings.MappingAsync() with { SoftwareLinkTypeId = linkType }, "test");
    }

    private static Task<int> ActionsAsync(Pipeline p, string status) =>
        p.QueryAsync(db => db.PlannedActions.CountAsync(a => a.Kind == "TopdeskSoftwareLinks" && a.Status == status));

    private static List<string> Listed(Pipeline p, string asset) =>
        p.Topdesk.GetGrid(asset, FakeTopdeskClient.InstalledOnGridField).Select(r => r["device"]!).Distinct().Order(StringComparer.Ordinal).ToList();

    private static async Task<List<string>> LinkedAsync(Pipeline p, string asset, string type = Type)
    {
        var ids = p.Topdesk.GetLinks(asset, type);
        return (await p.QueryAsync(db => db.Devices.Where(d => ids.Contains(d.TopdeskAssetId)).Select(d => d.TopdeskName).ToListAsync())).Order(StringComparer.Ordinal).ToList();
    }

    [Fact]
    public async Task Software_is_linked_to_the_devices_of_its_list_only_when_a_link_type_is_chosen()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        Assert.DoesNotContain(p.Topdesk.Writes, w => w.Kind == "links");

        await ChooseAsync(p, Type);
        await p.RunAsync();
        var assets = await p.QueryAsync(db => db.SoftwareVersions.Where(v => v.TopdeskAssetId != null && v.InstallCount > 0).Select(v => v.TopdeskAssetId!).ToListAsync());
        Assert.NotEmpty(assets);
        foreach (var a in assets) Assert.Equal(Listed(p, a), await LinkedAsync(p, a));

        // Nothing changed: nothing is written.
        var written = await ActionsAsync(p, "Executed");
        await p.RunAsync();
        Assert.Equal(written, await ActionsAsync(p, "Executed"));

        // A device that is left out of the sync loses its link, the others keep theirs.
        var asset = assets.MaxBy(a => p.Topdesk.GetLinks(a, Type).Count)!;
        var before = p.Topdesk.GetLinks(asset, Type);
        Assert.True(before.Count > 1);
        await p.Topdesk.ArchiveAssetAsync(before[0], null, CancellationToken.None);
        await p.RunAsync();
        Assert.Equal(before.Skip(1), p.Topdesk.GetLinks(asset, Type));

        // Another link type: the links move to it.
        await ChooseAsync(p, "link-depends-on");
        await p.RunAsync();
        Assert.Empty(p.Topdesk.GetLinks(asset, Type));
        Assert.Equal(before.Skip(1), p.Topdesk.GetLinks(asset, "link-depends-on"));
    }

    [Fact]
    public async Task Refused_devices_are_named_and_not_tried_again_the_same_day()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await ChooseAsync(p, "");
        await p.RunAsync();
        var asset = await p.QueryAsync(db => db.SoftwareVersions.Where(v => v.TopdeskAssetId != null).OrderByDescending(v => v.InstallCount).Select(v => v.TopdeskAssetId!).FirstAsync());
        var name = Listed(p, asset)[0];
        var device = await p.QueryAsync(db => db.Devices.Where(d => d.TopdeskName == name).Select(d => d.TopdeskAssetId).FirstAsync());
        p.Topdesk.Unlinkable.Add(device);

        await ChooseAsync(p, Type);
        Assert.Equal("partial", (await p.Orchestrator.RunAsync("manual")).Status);
        var errors = await p.QueryAsync(db => db.PlannedActions.Where(a => a.Kind == "TopdeskSoftwareLinks" && a.Status == "Failed" && a.Target == asset).Select(a => a.Error).ToListAsync());
        Assert.Contains(name, Assert.Single(errors));
        Assert.Equal(Listed(p, asset).Where(n => n != name), await LinkedAsync(p, asset));   // the others are linked

        var failed = await ActionsAsync(p, "Failed");
        await p.RunAsync();
        Assert.Equal(failed, await ActionsAsync(p, "Failed"));
        Assert.True(await p.QueryAsync(db => db.PendingChanges.AnyAsync(c => c.Kind == "TopdeskSoftwareLinks" && c.Target == asset && c.State == "Failed")));

        // The next day it is tried again, and now TOPdesk takes it.
        p.Topdesk.Unlinkable.Clear();
        await p.QueryAsync(db => db.SoftwareVersions.Where(v => v.TopdeskAssetId == asset).ExecuteUpdateAsync(s => s.SetProperty(v => v.LinksHash, v => v.LinksHash!.Substring(0, v.LinksHash.Length - 10) + "2020-01-01")));
        await p.RunAsync();
        Assert.Equal(Listed(p, asset), await LinkedAsync(p, asset));
        Assert.False(await p.QueryAsync(db => db.PendingChanges.AnyAsync(c => c.Kind == "TopdeskSoftwareLinks" && c.Target == asset)));
    }

    private static Task<int> LetAnHourPassAsync(Pipeline p) =>
        p.QueryAsync(db => db.SoftwareVersions.ExecuteUpdateAsync(s => s.SetProperty(v => v.LinksCheckedAt, v => v.LinksCheckedAt!.Value.AddHours(-1))));

    [Fact]
    public async Task Links_changed_by_hand_in_TOPdesk_are_corrected_within_the_hour()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await ChooseAsync(p, Type);
        await p.RunAsync();
        var asset = await p.QueryAsync(db => db.SoftwareVersions.Where(v => v.LinksHash != null).OrderByDescending(v => v.InstallCount).Select(v => v.TopdeskAssetId!).FirstAsync());
        var right = p.Topdesk.GetLinks(asset, Type).ToList();
        var written = await ActionsAsync(p, "Executed");

        // One removed, another one added by hand.
        p.Topdesk.EditLinks(asset, Type, l => { l.RemoveAt(0); l.Add(FakeTopdeskClient.AssetIdFor(9999)); });
        await p.RunAsync();
        Assert.Equal(0, p.Topdesk.LinkReads);   // compared less than an hour ago
        await LetAnHourPassAsync(p);
        await p.RunAsync();
        Assert.Equal(right, p.Topdesk.GetLinks(asset, Type));
        Assert.Equal(written + 1, await ActionsAsync(p, "Executed"));   // only the one that differed is written
        Assert.Contains("the links were changed in TOPdesk: 1 missing, 1 too many",
            await p.QueryAsync(db => db.PlannedActions.Where(a => a.Kind == "TopdeskSoftwareLinks").Select(a => a.Reason).ToListAsync()));

        // Right again: compared, not written.
        var reads = p.Topdesk.LinkReads;
        await LetAnHourPassAsync(p);
        await p.RunAsync();
        Assert.True(p.Topdesk.LinkReads > reads);
        Assert.Equal(written + 1, await ActionsAsync(p, "Executed"));
    }

    [Fact]
    public async Task No_links_and_not_tracked_remove_the_links()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await ChooseAsync(p, Type);
        await p.RunAsync();
        var versions = await p.QueryAsync(db => db.SoftwareVersions.AsNoTracking().Where(v => v.LinksHash != null).ToListAsync());
        Assert.True(versions.Select(v => v.ProductId).Distinct().Count() > 1);

        // One product is no longer tracked: only its links go.
        var product = versions[0].ProductId;
        await ActivatorUtilities.CreateInstance<AdminActionsService>(p.Services).SetSoftwareExcludedAsync(product, true, "test");
        await p.RunAsync();
        foreach (var v in versions) Assert.Equal(v.ProductId != product, p.Topdesk.GetLinks(v.TopdeskAssetId!, Type).Count > 0);

        // In dry run the removal is only shown, also in the runs after the first.
        await ChooseAsync(p, "");
        var settings = p.Services.GetRequiredService<SettingsStore>();
        await settings.SetAsync(SettingKeys.DryRun, new DryRunConfig { Global = true }, "test");
        await p.RunAsync();
        await p.RunAsync();
        var left = versions.Where(v => v.ProductId != product).ToList();
        Assert.All(left, v => Assert.NotEmpty(p.Topdesk.GetLinks(v.TopdeskAssetId!, Type)));
        Assert.Equal(left.Count, await p.QueryAsync(db => db.PendingChanges.CountAsync(c => c.Kind == "TopdeskSoftwareLinks" && c.Summary.StartsWith("Remove the links of"))));

        await settings.SetAsync(SettingKeys.DryRun, new DryRunConfig { Global = false }, "test");
        await p.RunAsync();
        Assert.All(versions, v => Assert.Empty(p.Topdesk.GetLinks(v.TopdeskAssetId!, Type)));
        Assert.False(await p.QueryAsync(db => db.SoftwareVersions.AnyAsync(v => v.LinksHash != null)));
        Assert.False(await p.QueryAsync(db => db.PendingChanges.AnyAsync(c => c.Kind == "TopdeskSoftwareLinks")));
    }

    [Fact]
    public async Task In_dry_run_the_links_are_only_shown()
    {
        await using var p = await Pipeline.CreateAsync();
        await ChooseAsync(p, Type);
        await p.RunAsync();
        Assert.True(await ActionsAsync(p, "Planned") > 0);
        Assert.DoesNotContain(p.Topdesk.Writes, w => w.Kind == "links");
        Assert.False(await p.QueryAsync(db => db.SoftwareVersions.AnyAsync(v => v.LinksHash != null)));
    }
}
