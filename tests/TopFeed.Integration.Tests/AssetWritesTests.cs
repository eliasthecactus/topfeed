using TopFeed.Core.Alerts;
using TopFeed.Infrastructure.Sync;
using TopFeed.Infrastructure.Topdesk;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;

namespace TopFeed.Integration.Tests;

/// <summary>The installed software grid on hardware assets and the status TopFeed sets (in use / inactive).</summary>
[Collection("pipeline")]
public sealed class AssetWritesTests
{
    [Fact]
    public async Task The_installed_software_is_listed_on_the_asset_and_written_again_only_when_it_changes()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var settings = p.Services.GetRequiredService<SettingsStore>();
        await settings.SetAsync(SettingKeys.TopdeskMapping, await settings.MappingAsync() with { InstalledSoftwareGridFieldId = FakeTopdeskClient.SoftwareGridField }, "test");
        await p.RunAsync();

        var device = await p.QueryAsync(db => db.Devices.Where(d => d.SoftwareGridHash != null)
            .OrderByDescending(d => db.DeviceSoftware.Count(s => s.DeviceId == d.Id)).FirstAsync());
        var installed = await p.QueryAsync(db => db.DeviceSoftware.Where(s => s.DeviceId == device.Id)
            .Join(db.SoftwareVersions, s => s.VersionId, v => v.Id, (s, v) => v)
            .Join(db.SoftwareProducts, v => v.ProductId, pr => pr.Id, (v, pr) => new { pr.DisplayName, v.Version, pr.Excluded }).ToListAsync());
        var grid = p.Topdesk.GetGrid(device.TopdeskAssetId, FakeTopdeskClient.SoftwareGridField);
        Assert.True(grid.Count >= 2);
        Assert.Equal(installed.Count(i => !i.Excluded), grid.Count);
        Assert.All(grid, row => Assert.Contains(installed, i => i.DisplayName == row["product"] && i.Version == row["version"]));
        Assert.All(grid, row => Assert.False(string.IsNullOrEmpty(row["source"])));
        // Sorted by product name.
        Assert.Equal(grid.Select(r => r["product"]).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList(), grid.Select(r => r["product"]).ToList());

        var written = await p.QueryAsync(db => db.PlannedActions.CountAsync(a => a.Kind == "TopdeskInstalledSoftwareGrid"));
        await p.RunAsync();
        Assert.Equal(written, await p.QueryAsync(db => db.PlannedActions.CountAsync(a => a.Kind == "TopdeskInstalledSoftwareGrid")));
    }

    private static async Task<SettingsStore> SetStatusWritesAsync(Pipeline p)
    {
        var settings = p.Services.GetRequiredService<SettingsStore>();
        var rules = await settings.RulesAsync();
        await settings.SetAsync(SettingKeys.Rules, rules with { SetTopdeskStatus = true, StatusForInactive = "inactive", StatusForInUse = "in use" }, "test");
        return settings;
    }

    [Fact]
    public async Task An_asset_in_use_that_the_sources_show_as_inactive_is_set_to_inactive_without_an_inactivity_alert()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await SetStatusWritesAsync(p);
        await p.RunAsync();

        var changed = await p.QueryAsync(db => db.Devices.Where(d => d.StatusSetByTopFeed == "inactive").ToListAsync());
        Assert.NotEmpty(changed);
        foreach (var d in changed)
        {
            Assert.Equal("inactive", d.ActivityState);
            Assert.Equal("inactive", (await p.Topdesk.GetAssetAsync(d.TopdeskAssetId, default))!.Status);
        }
        var ids = changed.Select(d => (Guid?)d.Id).ToList();
        Assert.False(await p.QueryAsync(db => db.Alerts.AnyAsync(a => a.Type == nameof(AlertType.DeviceInactive) && a.Status == "open" && ids.Contains(a.DeviceId))));
        // Only devices in use were changed, and nothing else changes in the next run.
        var actions = await p.QueryAsync(db => db.PlannedActions.CountAsync(a => a.Kind == "TopdeskAssetStatus"));
        Assert.Equal(changed.Count, actions);
        await p.RunAsync();
        Assert.Equal(actions, await p.QueryAsync(db => db.PlannedActions.CountAsync(a => a.Kind == "TopdeskAssetStatus")));
    }

    [Fact]
    public async Task In_dry_run_the_status_is_only_planned_and_the_alert_stays()
    {
        await using var p = await Pipeline.CreateAsync();
        await SetStatusWritesAsync(p);
        await p.RunAsync();

        var planned = await p.QueryAsync(db => db.PlannedActions.Where(a => a.Kind == "TopdeskAssetStatus").ToListAsync());
        Assert.NotEmpty(planned);
        Assert.False(await p.QueryAsync(db => db.Devices.AnyAsync(d => d.StatusSetByTopFeed != null)));
        var ids = planned.Select(a => a.DeviceId).ToList();
        Assert.True(await p.QueryAsync(db => db.Alerts.AnyAsync(a => a.Type == nameof(AlertType.DeviceInactive) && a.Status == "open" && ids.Contains(a.DeviceId))));
    }
}
