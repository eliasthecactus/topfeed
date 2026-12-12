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

    [Fact]
    public async Task The_network_adapters_are_listed_on_the_asset_once_per_source_and_written_again_only_when_they_change()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var settings = p.Services.GetRequiredService<SettingsStore>();
        await settings.SetAsync(SettingKeys.TopdeskMapping, await settings.MappingAsync() with { NetworkGridFieldId = FakeTopdeskClient.NetworkGridField }, "test");
        await p.RunAsync();

        var devices = await p.QueryAsync(db => db.Devices.Where(d => d.NetworkGridHash != null).ToListAsync());
        Assert.NotEmpty(devices);
        foreach (var d in devices.Take(10))
        {
            var records = await p.QueryAsync(db => db.SourceRecords.Where(r => r.DeviceId == d.Id && r.SupersededBy == null).ToListAsync());
            var expected = records.SelectMany(r => SourceRecordJson.Read(r.NormalizedJson, null).Adapters
                    .Select(a => (r.Source, Mac: Core.Normalization.MacAddressNormalizer.Normalize(a.Mac))))
                .Where(x => x.Mac is not null).Distinct().Count();
            var grid = p.Topdesk.GetGrid(d.TopdeskAssetId, FakeTopdeskClient.NetworkGridField);
            Assert.Equal(expected, grid.Count);
            Assert.All(grid, row => Assert.Matches("^([0-9A-F]{2}:){5}[0-9A-F]{2}$", row["mac"]!));
            Assert.Equal(grid.Count, grid.Select(r => (r["mac"], r["source"])).Distinct().Count());
        }

        var written = await p.QueryAsync(db => db.PlannedActions.CountAsync(a => a.Kind == "TopdeskNetworkGrid"));
        await p.RunAsync();
        Assert.Equal(written, await p.QueryAsync(db => db.PlannedActions.CountAsync(a => a.Kind == "TopdeskNetworkGrid")));
    }

    [Fact]
    public async Task The_activity_goes_into_a_mapped_dropdown_and_follows_the_sources()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var settings = p.Services.GetRequiredService<SettingsStore>();
        var mapping = await settings.MappingAsync();
        await settings.SetAsync(SettingKeys.TopdeskMapping, mapping with
        {
            HardwareTemplates = mapping.HardwareTemplates.Select(t => t with
            {
                Fields = [.. t.Fields, new Core.Reconciliation.FieldMapping(Core.Model.FieldKeys.Activity, "state", Core.Reconciliation.FieldOwnership.TopFeedOwns)],
            }).ToList(),
        }, "test");
        // The first run finds the inactive devices; the second writes their new activity.
        await p.RunAsync();
        await p.RunAsync();

        var devices = await p.QueryAsync(db => db.Devices.Where(d => d.TopdeskAssetId != "" && !d.TopdeskArchived && !d.IgnoreDynamicSync).ToListAsync());
        Assert.Contains(devices, d => d.ActivityState == "inactive");
        Assert.Contains(devices, d => d.ActivityState == "active");
        foreach (var d in devices.Where(d => d.ActivityState is "active" or "inactive"))
        {
            var asset = await p.Topdesk.GetAssetAsync(d.TopdeskAssetId, default);
            Assert.Equal(d.ActivityState == "active" ? "state-active" : "state-inactive", asset!.Fields.GetValueOrDefault("state"));
        }
    }

    [Fact]
    public async Task A_grid_TOPdesk_refuses_is_tried_once_per_run_and_the_rest_waits_for_the_next_run()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var settings = p.Services.GetRequiredService<SettingsStore>();
        await settings.SetAsync(SettingKeys.TopdeskMapping, await settings.MappingAsync() with { SourcesGridFieldId = FakeTopdeskClient.SourcesGridField }, "test");
        p.Topdesk.FailGridWrites = true;
        var summary = await p.Orchestrator.RunAsync("manual");
        Assert.Equal("partial", summary.Status);

        // One try per kind of grid: the sources grid here, and the "installed on" grid of the software assets.
        var failedKinds = await p.QueryAsync(db => db.PlannedActions.Where(a => a.Status == "Failed").Select(a => a.Kind).ToListAsync());
        Assert.Equal(failedKinds.Count, failedKinds.Distinct().Count());
        Assert.Equal(failedKinds.Count, p.Topdesk.GridWriteAttempts);
        Assert.Equal(1, await p.QueryAsync(db => db.PlannedActions.CountAsync(a => a.Kind == "TopdeskSourcesGrid" && a.Status == "Failed")));
        Assert.Contains("grid write(s) not tried after TOPdesk refused one", summary.Summary);
        // The other writes of the run still happen, and the grids wait in the pending list.
        Assert.True(await p.QueryAsync(db => db.PlannedActions.CountAsync(a => a.Status == "Executed")) > 0);
        Assert.True(await p.QueryAsync(db => db.PendingChanges.CountAsync(a => a.Kind == "TopdeskSourcesGrid")) > 1);

        p.Topdesk.FailGridWrites = false;
        await p.RunAsync();
        Assert.Equal(0, await p.QueryAsync(db => db.PendingChanges.CountAsync(a => a.Kind == "TopdeskSourcesGrid")));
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
