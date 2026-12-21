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
    public async Task The_network_adapters_are_listed_on_the_asset_once_each_and_written_again_only_when_they_change()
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
                    .Select(a => Core.Normalization.MacAddressNormalizer.Normalize(a.Mac)))
                .Where(mac => mac is not null).Distinct().Count();
            var grid = p.Topdesk.GetGrid(d.TopdeskAssetId, FakeTopdeskClient.NetworkGridField);
            Assert.Equal(expected, grid.Count);
            Assert.All(grid, row => Assert.Matches("^([0-9A-F]{2}:){5}[0-9A-F]{2}$", row["mac"]!));
            Assert.Equal(grid.Count, grid.Select(r => r["mac"]).Distinct().Count());
        }

        var written = await p.QueryAsync(db => db.PlannedActions.CountAsync(a => a.Kind == "TopdeskNetworkGrid"));
        await p.RunAsync();
        Assert.Equal(written, await p.QueryAsync(db => db.PlannedActions.CountAsync(a => a.Kind == "TopdeskNetworkGrid")));
    }

    [Fact]
    public async Task Addresses_of_an_adapter_that_could_not_be_read_stay_and_a_new_one_is_a_change()
    {
        await using var p = await Pipeline.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        async Task<(Core.Model.NetworkAdapter Adapter, int Changed)> StoreAsync(string[]? ips, params string[] unread)
        {
            var r = new Core.Model.SourceRecord
            {
                Source = Core.Model.SourceKind.VCenter, RecordId = "vm", LastSeen = now, Ids = new Core.Model.Identifiers { Hostname = "net-vm" }, UnreadFields = unread,
                Adapters = [new Core.Model.NetworkAdapter("00:50:56:A2:00:01", Core.Model.AdapterType.Virtual, IpAddresses: ips)],
            };
            var stats = await p.QueryAsync(async db => await RecordStore.UpsertAsync(db, "vc-x", [r], true, true, new Core.Matching.MatchSettings(), DateTimeOffset.UtcNow, default));
            var json = await p.QueryAsync(db => db.SourceRecords.AsNoTracking().Where(x => x.IntegrationId == "vc-x").Select(x => x.NormalizedJson).SingleAsync());
            return (Json.Read<Core.Model.SourceRecord>(json).Adapters[0], stats.Changed);
        }

        await StoreAsync(["10.0.0.5"]);
        Assert.Equal(1, (await StoreAsync(["10.0.0.6"])).Changed);
        var off = await StoreAsync(null, Core.Model.SourceRecord.UnreadAdapterDetails);
        Assert.Equal(["10.0.0.6"], off.Adapter.IpAddresses!);
        Assert.Equal(0, off.Changed);
        Assert.Null((await StoreAsync(null)).Adapter.IpAddresses); // read, and there is none
    }

    [Fact]
    public async Task Columns_added_to_the_grid_in_TOPdesk_are_filled_in_the_next_run()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        p.Topdesk.GridColumns[FakeTopdeskClient.NetworkGridField] = ["mac", "type", "description", "ip_addresses", "source"];
        var settings = p.Services.GetRequiredService<SettingsStore>();
        await settings.SetAsync(SettingKeys.TopdeskMapping, await settings.MappingAsync() with { NetworkGridFieldId = FakeTopdeskClient.NetworkGridField }, "test");
        await p.RunAsync();
        await p.RunAsync();
        var devices = await p.QueryAsync(db => db.Devices.Where(d => d.NetworkGridHash != null).Select(d => d.TopdeskAssetId).ToListAsync());
        Assert.NotEmpty(devices);
        Assert.All(devices, id => Assert.All(p.Topdesk.GetGrid(id, FakeTopdeskClient.NetworkGridField), row => Assert.False(row.ContainsKey("gateway"))));
        var before = await p.QueryAsync(db => db.PlannedActions.CountAsync(a => a.Kind == "TopdeskNetworkGrid"));

        // The admin adds columns for the gateway, the DNS servers and DHCP to the grid in TOPdesk.
        p.Topdesk.GridColumns[FakeTopdeskClient.NetworkGridField] = ["mac", "type", "description", "ip_addresses", "source", "gateway", "dns_servers", "dhcp"];
        await p.RunAsync();
        var after = await p.QueryAsync(db => db.PlannedActions.CountAsync(a => a.Kind == "TopdeskNetworkGrid"));
        Assert.Equal(devices.Count, after - before);
        Assert.Contains(await p.QueryAsync(db => db.PlannedActions.Where(a => a.Kind == "TopdeskNetworkGrid").Select(a => a.Reason).ToListAsync()),
            r => r == $"the columns of the TOPdesk grid '{FakeTopdeskClient.NetworkGridField}' changed");
        Assert.Contains(devices, id => p.Topdesk.GetGrid(id, FakeTopdeskClient.NetworkGridField).Any(row => row.ContainsKey("dhcp")));

        // Unchanged columns: nothing is written again.
        await p.RunAsync();
        Assert.Equal(after, await p.QueryAsync(db => db.PlannedActions.CountAsync(a => a.Kind == "TopdeskNetworkGrid")));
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

    private static async Task MapActivityAsync(Pipeline p)
    {
        var settings = p.Services.GetRequiredService<SettingsStore>();
        var mapping = await settings.MappingAsync();
        await settings.SetAsync(SettingKeys.TopdeskMapping, mapping with
        {
            HardwareTemplates = mapping.HardwareTemplates.Select(t => t with
            {
                Fields = [.. t.Fields, new Core.Reconciliation.FieldMapping(Core.Model.FieldKeys.Activity, "state", Core.Reconciliation.FieldOwnership.TopFeedOwns)],
            }).ToList(),
        }, "test");
    }

    [Fact]
    public async Task Dropdown_options_no_asset_has_yet_are_read_from_TOPdesk()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        // The templates name no options and no asset has a value in the field yet: only the dropdown endpoint knows them.
        p.TopdeskOverride = new HookedTopdesk(p.Topdesk) { NoTemplateOptions = true };
        await MapActivityAsync(p);
        await p.RunAsync();
        await p.RunAsync();

        var devices = await p.QueryAsync(db => db.Devices.Where(d => d.TopdeskAssetId != "" && !d.TopdeskArchived && !d.IgnoreDynamicSync
                                                                      && (d.ActivityState == "active" || d.ActivityState == "inactive")).ToListAsync());
        Assert.NotEmpty(devices);
        foreach (var d in devices)
            Assert.Equal(d.ActivityState == "active" ? "state-active" : "state-inactive", (await p.Topdesk.GetAssetAsync(d.TopdeskAssetId, default))!.Fields.GetValueOrDefault("state"));
        Assert.DoesNotContain(await p.QueryAsync(db => db.PlannedActions.Where(a => a.Status == "Failed").Select(a => a.Error).ToListAsync()),
            e => e != null && e.Contains("state"));
    }

    [Fact]
    public async Task A_value_TOPdesk_refuses_does_not_hold_back_the_other_fields_and_shows_on_the_device()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        // No way to learn the options: the activity goes out as text, and TOPdesk refuses it as it does a wrong option.
        p.TopdeskOverride = new HookedTopdesk(p.Topdesk) { NoTemplateOptions = true, NoDropdownEndpoint = true };
        await MapActivityAsync(p);
        await p.Orchestrator.RunAsync("manual");

        var refused = await p.QueryAsync(db => db.PlannedActions.Where(a => a.Kind == "TopdeskFieldUpdate" && a.Status == "Failed" && a.Summary.Contains("refused")).ToListAsync());
        Assert.NotEmpty(refused);
        foreach (var r in refused)
        {
            Assert.Contains("TOPdesk refused", r.Error);
            Assert.Contains("Drop-down-Wert ist ungültig", r.Error);
            // The same asset got its other fields in the same run.
            Assert.True(await p.QueryAsync(db => db.PlannedActions.AnyAsync(a => a.Kind == "TopdeskFieldUpdate" && a.Status == "Executed" && a.Target == r.Target && a.RunId == r.RunId)));
            var asset = await p.Topdesk.GetAssetAsync(r.Target, default);
            Assert.Null(asset!.Fields.GetValueOrDefault("state"));
            var device = await p.QueryAsync(db => db.Devices.SingleAsync(d => d.TopdeskAssetId == r.Target));
            Assert.Contains("TOPdesk refused", device.WriteNotesJson);
        }

        // The next run has only the refused field left to write: TOPdesk refuses all of it, and the note stays.
        await p.QueryAsync(db => db.Devices.ExecuteUpdateAsync(s => s.SetProperty(d => d.Dirty, true)));
        await p.Orchestrator.RunAsync("manual");
        var second = await p.QueryAsync(db => db.PlannedActions.Where(a => a.Kind == "TopdeskFieldUpdate" && a.Status == "Failed" && a.Summary.EndsWith("(refused)"))
            .Select(a => a.Target).ToListAsync());
        Assert.NotEmpty(second);
        foreach (var target in second)
            Assert.Contains("TOPdesk refused", await p.QueryAsync(db => db.Devices.Where(d => d.TopdeskAssetId == target).Select(d => d.WriteNotesJson).SingleAsync()));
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
    public async Task An_archived_asset_the_sources_still_report_comes_out_of_the_archive()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await SetStatusWritesAsync(p);
        await p.RunAsync();
        var recent = DateTimeOffset.UtcNow.AddDays(-7);
        var device = await p.QueryAsync(db => db.Devices.AsNoTracking()
            .Where(d => d.ActivityState == "active" && d.LastStrongSeenAt > recent && !d.TopdeskArchived && !d.IgnoreDynamicSync && d.TopdeskAssetId != "")
            .OrderBy(d => d.TopdeskName).FirstAsync());
        await p.Topdesk.ArchiveAssetAsync(device.TopdeskAssetId, null, default);

        await p.RunAsync();

        var asset = (await p.Topdesk.GetAssetAsync(device.TopdeskAssetId, default))!;
        Assert.False(asset.Archived);
        Assert.Equal("in use", asset.Status);
        var after = await p.QueryAsync(db => db.Devices.AsNoTracking().SingleAsync(d => d.Id == device.Id));
        Assert.False(after.TopdeskArchived);
        Assert.Equal("in use", after.StatusSetByTopFeed);
        var action = await p.QueryAsync(db => db.PlannedActions.SingleAsync(a => a.Kind == "TopdeskAssetStatus" && a.DeviceId == device.Id && a.Status == "Executed"));
        Assert.StartsWith($"Take {device.TopdeskName} out of the archive", action.Summary);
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
