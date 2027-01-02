using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using TopFeed.Infrastructure.Topdesk;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace TopFeed.Integration.Tests;

/// <summary>The lists TopFeed writes to TOPdesk: compared with TOPdesk and repaired, and with the mark of software that is no longer reported.</summary>
[Collection("pipeline")]
public sealed class GridCheckTests : IDisposable
{
    private readonly int _limit = DeviceProcessor.GridChecksPerRun;
    public GridCheckTests() => DeviceProcessor.GridChecksPerRun = 10_000;
    public void Dispose() => DeviceProcessor.GridChecksPerRun = _limit;

    private const string OnSoftware = FakeTopdeskClient.InstalledOnGridField;
    private static readonly (string Field, string Kind)[] OnDevices =
    [
        (FakeTopdeskClient.SoftwareGridField, "TopdeskInstalledSoftwareGrid"), (FakeTopdeskClient.SourcesGridField, "TopdeskSourcesGrid"), (FakeTopdeskClient.NetworkGridField, "TopdeskNetworkGrid"),
        (FakeTopdeskClient.DrivesGridField, "TopdeskDrivesGrid"),
    ];

    private static async Task<Pipeline> StartAsync(bool live = true)
    {
        var p = await Pipeline.CreateAsync(live: live);
        var settings = p.Services.GetRequiredService<SettingsStore>();
        await settings.SetAsync(SettingKeys.TopdeskMapping, await settings.MappingAsync() with
        {
            InstalledSoftwareGridFieldId = FakeTopdeskClient.SoftwareGridField, SourcesGridFieldId = FakeTopdeskClient.SourcesGridField, NetworkGridFieldId = FakeTopdeskClient.NetworkGridField,
            DrivesGridFieldId = FakeTopdeskClient.DrivesGridField,
        }, "test");
        await p.RunAsync();
        return p;
    }

    /// <summary>The comparisons are due again, as an hour later.</summary>
    private static async Task LetAnHourPassAsync(Pipeline p)
    {
        await p.QueryAsync(db => db.SoftwareVersions.ExecuteUpdateAsync(s => s.SetProperty(v => v.GridCheckAfter, (DateTimeOffset?)null)));
        await p.QueryAsync(db => db.Devices.ExecuteUpdateAsync(s => s.SetProperty(v => v.GridCheckAfter, (DateTimeOffset?)null)));
    }

    private static Task<List<PlannedActionEntity>> WritesAsync(Pipeline p, string status = "Executed") =>
        p.QueryAsync(db => db.PlannedActions.AsNoTracking().Where(a => a.Kind.EndsWith("Grid") && a.Status == status).ToListAsync());

    private static Task<SoftwareVersionEntity> BiggestAsync(Pipeline p) =>
        p.QueryAsync(db => db.SoftwareVersions.AsNoTracking().Where(v => v.GridHash != null && v.TopdeskAssetId != null).OrderByDescending(v => v.InstallCount).ThenBy(v => v.Id).FirstAsync());

    private static Task<DeviceEntity> DeviceAsync(Pipeline p) =>
        p.QueryAsync(db => db.Devices.AsNoTracking().Where(d => d.SoftwareGridHash != null && d.SourcesGridHash != null && d.NetworkGridHash != null && d.DrivesGridHash != null && !d.TopdeskArchived && !d.IgnoreDynamicSync)
            .OrderByDescending(d => db.DeviceSoftware.Count(s => s.DeviceId == d.Id)).ThenBy(d => d.Id).FirstAsync());

    [Fact]
    public async Task Lists_changed_by_hand_in_TOPdesk_are_corrected()
    {
        await using var p = await StartAsync();
        await LetAnHourPassAsync(p);
        await p.RunAsync();
        var before = (await WritesAsync(p)).Count;
        var asset = (await BiggestAsync(p)).TopdeskAssetId!;
        var device = (await DeviceAsync(p)).TopdeskAssetId;
        var right = p.Topdesk.GetGrid(asset, OnSoftware);
        var rightOnDevice = OnDevices.ToDictionary(g => g.Field, g => p.Topdesk.GetGrid(device, g.Field));
        Assert.True(right.Count > 1);

        // One row deleted, one changed, one added by hand.
        p.Topdesk.EditGrid(asset, OnSoftware, rows =>
        {
            rows.RemoveAt(0);
            rows[0] = new Dictionary<string, string?>(rows[0]) { ["hostname"] = "changed-by-hand" };
            rows.Add(new Dictionary<string, string?> { ["device"] = "SOMEONE-ELSE", ["source"] = "Intune" });
        });
        foreach (var (field, _) in OnDevices) p.Topdesk.EditGrid(device, field, rows => rows.RemoveAt(0));

        // Compared a moment ago: not read again yet.
        var compared = p.Topdesk.GridCompares;
        await p.RunAsync();
        Assert.Equal(compared, p.Topdesk.GridCompares);

        await LetAnHourPassAsync(p);
        await p.RunAsync();
        Assert.Equal(right, p.Topdesk.GetGrid(asset, OnSoftware));
        foreach (var (field, _) in OnDevices) Assert.Equal(rightOnDevice[field], p.Topdesk.GetGrid(device, field));
        var writes = (await WritesAsync(p)).OrderByDescending(a => a.CreatedAt).ToList();
        Assert.Equal(before + 5, writes.Count);   // only the lists that differed
        Assert.Equal("the list was changed in TOPdesk: 1 missing, 1 changed, 1 too many", Assert.Single(writes.Take(5), a => a.Kind == "TopdeskSoftwareGrid").Reason);
        foreach (var (_, kind) in OnDevices) Assert.Equal("the list was changed in TOPdesk: 1 missing", Assert.Single(writes.Take(5), a => a.Kind == kind).Reason);

        // Right again: compared, not written.
        await LetAnHourPassAsync(p);
        await p.RunAsync();
        Assert.Equal(before + 5, (await WritesAsync(p)).Count);
    }

    [Fact]
    public async Task A_written_list_shows_what_TOPdesk_had_before_and_has_now()
    {
        await using var p = await StartAsync();
        var device = (await DeviceAsync(p)).TopdeskAssetId;
        var asset = (await BiggestAsync(p)).TopdeskAssetId!;
        // The first write: nothing was there, every row is new.
        var first = (await WritesAsync(p)).Single(a => a.Target == device && a.Kind == "TopdeskInstalledSoftwareGrid");
        Assert.All(Json.Read<Dictionary<string, string?>>(first.Before!).Values, Assert.Null);
        Assert.Equal(p.Topdesk.GetGrid(device, FakeTopdeskClient.SoftwareGridField).Count, Json.Read<Dictionary<string, string?>>(first.After!).Count);

        string changed = "", version = "", removed = "";
        p.Topdesk.EditGrid(device, FakeTopdeskClient.SoftwareGridField, rows =>
        {
            (changed, version, removed) = (rows[0]["product"]!, rows[0]["version"]!, rows[1]["product"]!);
            rows[0] = new Dictionary<string, string?>(rows[0]) { ["version"] = "0.0.1" };
            rows.RemoveAt(1);
            rows.Add(new Dictionary<string, string?> { ["product"] = "By hand & by me", ["version"] = "9", ["source"] = "Me" });
        });
        var gone = "";
        p.Topdesk.EditGrid(asset, OnSoftware, rows => { gone = rows[0]["device"]!; rows.RemoveAt(0); });
        foreach (var (field, _) in OnDevices.Skip(1)) p.Topdesk.EditGrid(device, field, rows => rows.RemoveAt(0));
        await LetAnHourPassAsync(p);
        await p.RunAsync();

        var writes = (await WritesAsync(p)).Where(a => a.Id > first.Id && a.RunId != first.RunId).ToList();
        var software = writes.Single(a => a.Target == device && a.Kind == "TopdeskInstalledSoftwareGrid");
        var (before, after) = (Json.Read<Dictionary<string, string?>>(software.Before!), Json.Read<Dictionary<string, string?>>(software.After!));
        Assert.Equal(new[] { changed, removed, "By hand & by me" }.Order(), before.Keys.Order());
        Assert.Equal(before.Keys.Order(), after.Keys.Order());
        Assert.Equal(("version: 0.0.1", $"version: {version}"), (before[changed], after[changed]));
        Assert.Null(before[removed]);
        Assert.Contains("version: ", after[removed]);
        Assert.Equal(("version: 9, source: Me", null), (before["By hand & by me"], after["By hand & by me"]));
        // The other lists as well: one row that was missing in each.
        Assert.Equal(gone, Assert.Single(Json.Read<Dictionary<string, string?>>(writes.Single(a => a.Target == asset).After!)).Key);
        foreach (var (_, kind) in OnDevices.Skip(1))
            Assert.Null(Assert.Single(Json.Read<Dictionary<string, string?>>(writes.Single(a => a.Target == device && a.Kind == kind).Before!)).Value);
    }

    [Fact]
    public async Task A_list_that_is_only_planned_says_that_the_one_in_TOPdesk_was_not_read()
    {
        await using var p = await StartAsync(live: false);
        var never = await p.QueryAsync(db => db.PendingChanges.AsNoTracking().Where(c => c.Kind == "TopdeskInstalledSoftwareGrid").ToListAsync());
        Assert.NotEmpty(never);
        Assert.All(never, c => Assert.Null(c.Before));   // never written
        await p.QueryAsync(db => db.Devices.ExecuteUpdateAsync(s => s.SetProperty(d => d.SoftwareGridHash, "written before").SetProperty(d => d.Dirty, true)));
        await p.RunAsync();
        Assert.All(await p.QueryAsync(db => db.PendingChanges.AsNoTracking().Where(c => c.Kind == "TopdeskInstalledSoftwareGrid").ToListAsync()), c => Assert.Equal(GridChange.NotRead, c.Before));
    }

    [Fact]
    public void Signs_are_shown_as_they_are()
    {
        var shown = TopFeed.Host.Components.Shared.JsonView.Pretty("""[{"product":"Veeam Backup \u0026 Replication"},{"product":"Notepad\u002B\u002B"}]""");
        Assert.Contains("Veeam Backup & Replication", shown);
        Assert.Contains("Notepad++", shown);
    }

    [Fact]
    public async Task Only_so_many_are_compared_in_a_run_and_the_others_have_their_turn_next()
    {
        await using var p = await StartAsync();
        await p.RunAsync();
        await LetAnHourPassAsync(p);
        DeviceProcessor.GridChecksPerRun = 4;
        Task<int> Devices() => p.QueryAsync(db => db.Devices.CountAsync(d => d.GridCheckAfter != null));
        Task<int> Versions() => p.QueryAsync(db => db.SoftwareVersions.CountAsync(v => v.GridCheckAfter != null));
        await p.RunAsync();
        var (devices, versions) = (await Devices(), await Versions());
        Assert.InRange(devices, 1, 20);
        Assert.InRange(versions, 1, 20);
        await p.RunAsync();
        Assert.Equal((devices * 2, versions * 2), (await Devices(), await Versions()));
    }

    [Fact]
    public async Task A_new_last_seen_date_alone_is_no_difference()
    {
        await using var p = await StartAsync();
        var written = (await WritesAsync(p)).Count;
        await p.QueryAsync(db => db.DeviceSoftware.ExecuteUpdateAsync(s => s.SetProperty(x => x.LastSeenAt, x => x.LastSeenAt!.Value.AddDays(1))));
        await LetAnHourPassAsync(p);
        await p.RunAsync();
        Assert.True(p.Topdesk.GridCompares > 0);
        Assert.Equal(written, (await WritesAsync(p)).Count);
    }

    [Fact]
    public async Task In_dry_run_the_repair_is_shown_until_it_may_be_written()
    {
        await using var p = await StartAsync();
        var asset = (await BiggestAsync(p)).TopdeskAssetId!;
        var device = await DeviceAsync(p);
        var settings = p.Services.GetRequiredService<SettingsStore>();
        await settings.SetAsync(SettingKeys.DryRun, new DryRunConfig { Global = true }, "test");
        var right = p.Topdesk.GetGrid(asset, OnSoftware);
        var rightOnDevice = p.Topdesk.GetGrid(device.TopdeskAssetId, FakeTopdeskClient.SoftwareGridField);
        p.Topdesk.EditGrid(asset, OnSoftware, r => r.Clear());
        p.Topdesk.EditGrid(device.TopdeskAssetId, FakeTopdeskClient.SoftwareGridField, r => r.Clear());
        await LetAnHourPassAsync(p);
        await p.RunAsync();
        await p.RunAsync();
        Assert.Empty(p.Topdesk.GetGrid(asset, OnSoftware));
        var pending = await p.QueryAsync(db => db.PendingChanges.Where(c => c.Kind.EndsWith("Grid")).Select(c => c.Target).ToListAsync());
        Assert.Equal(new[] { asset, device.TopdeskAssetId }.Order(), pending.Order());

        await settings.SetAsync(SettingKeys.DryRun, new DryRunConfig { Global = false }, "test");
        await p.RunAsync();
        Assert.Equal(right, p.Topdesk.GetGrid(asset, OnSoftware));
        Assert.Equal(rightOnDevice, p.Topdesk.GetGrid(device.TopdeskAssetId, FakeTopdeskClient.SoftwareGridField));
        Assert.False(await p.QueryAsync(db => db.PendingChanges.AnyAsync(c => c.Kind.EndsWith("Grid"))));
    }

    [Fact]
    public async Task A_value_TOPdesk_keeps_in_another_form_is_not_written_every_hour()
    {
        await using var p = await StartAsync();
        p.Topdesk.StoreGridValue = (column, value) => column == "since" ? value + "T00:00:00Z" : value;
        var device = await DeviceAsync(p);
        p.Topdesk.EditGrid(device.TopdeskAssetId, FakeTopdeskClient.SourcesGridField, r => r.RemoveAt(0));
        await LetAnHourPassAsync(p);
        await p.RunAsync();
        var written = (await WritesAsync(p)).Count;
        Assert.True((await DeviceAsync(p)).GridCheckAfter > DateTimeOffset.UtcNow.AddDays(6));
        Assert.Contains("look different in TOPdesk right after they were written", await p.QueryAsync(db => db.SyncRuns.OrderByDescending(r => r.StartedAt).Select(r => r.Summary).FirstAsync()));
        await p.RunAsync();
        Assert.Equal(written, (await WritesAsync(p)).Count);
    }

    [Fact]
    public async Task After_an_update_the_lists_left_for_a_week_are_compared_at_once()
    {
        await using var p = await StartAsync();
        DateTimeOffset week = DateTimeOffset.UtcNow.AddDays(6), soon = DateTimeOffset.UtcNow.AddMinutes(30);
        var (device, version) = (await DeviceAsync(p), await BiggestAsync(p));
        await p.QueryAsync(async db =>
        {
            await db.Devices.ExecuteUpdateAsync(s => s.SetProperty(d => d.GridCheckAfter, d => d.Id == device.Id ? week : soon));
            await db.SoftwareVersions.ExecuteUpdateAsync(s => s.SetProperty(v => v.GridCheckAfter, v => v.Id == version.Id ? week : soon));
            var s = await db.Settings.SingleAsync(x => x.Key == SyncOrchestrator.RemergeStateKey);
            s.ValueJson = Json.Write(new { LastRemerge = DateTimeOffset.UtcNow.AddHours(-1), Rules = 1 });
            return await db.SaveChangesAsync();
        });
        p.Topdesk.EditGrid(device.TopdeskAssetId, FakeTopdeskClient.SoftwareGridField, r => r.Add(new Dictionary<string, string?> { ["product"] = "Stuck", ["source"] = "Intune" }));
        p.Topdesk.EditGrid(version.TopdeskAssetId!, OnSoftware, r => r.Add(new Dictionary<string, string?> { ["device"] = "Stuck" }));

        await p.RunAsync();   // merges every device, and a device is compared only once that is done
        await p.RunAsync();
        Assert.DoesNotContain(p.Topdesk.GetGrid(device.TopdeskAssetId, FakeTopdeskClient.SoftwareGridField), r => r["product"] == "Stuck");
        Assert.DoesNotContain(p.Topdesk.GetGrid(version.TopdeskAssetId!, OnSoftware), r => r["device"] == "Stuck");
        // Only those: the others keep their turn.
        Assert.Equal(1, await p.QueryAsync(db => db.Devices.CountAsync(d => d.GridCheckAfter > DateTimeOffset.UtcNow.AddMinutes(31))));
    }

    [Fact]
    public async Task Failed_comparisons_stop_after_three_and_write_nothing()
    {
        await using var p = await StartAsync();
        var written = (await WritesAsync(p)).Count;
        p.Topdesk.FailGridCompares = true;
        await LetAnHourPassAsync(p);
        var compares = p.Topdesk.GridCompares;
        await p.RunAsync();
        Assert.Equal(compares + 6, p.Topdesk.GridCompares);   // three on devices, three on software assets
        Assert.Equal(written, (await WritesAsync(p)).Count);
        Assert.Contains("could not be compared with TOPdesk", await p.QueryAsync(db => db.SyncRuns.OrderByDescending(r => r.StartedAt).Select(r => r.Summary).FirstAsync()));
    }

    [Fact]
    public async Task Software_that_is_no_longer_reported_is_marked_in_both_lists()
    {
        await using var p = await StartAsync();
        var version = await BiggestAsync(p);
        var asset = version.TopdeskAssetId!;
        Assert.All(p.Topdesk.GetGrid(asset, OnSoftware), r => Assert.Equal("Installed", r["status"]));
        var deviceName = p.Topdesk.GetGrid(asset, OnSoftware)[0]["device"];
        var device = await p.QueryAsync(db => db.Devices.AsNoTracking().FirstAsync(d => d.TopdeskName == deviceName));
        var product = await p.QueryAsync(db => db.SoftwareProducts.Where(x => x.Id == version.ProductId).Select(x => x.DisplayName).FirstAsync());
        var written = (await WritesAsync(p)).Count;

        // As after a report without it. The device itself is not merged again here: that would find it in the demo report.
        var since = new DateTimeOffset(2026, 11, 3, 12, 0, 0, TimeSpan.Zero);
        await p.QueryAsync(db => db.DeviceSoftware.Where(s => s.DeviceId == device.Id && s.VersionId == version.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.MissingSince, since).SetProperty(x => x.MissingCount, 1)));
        await p.RunAsync();
        var rows = p.Topdesk.GetGrid(asset, OnSoftware);
        Assert.Equal("Not reported since 2026-11-03", rows.Single(r => r["device"] == deviceName)["status"]);
        Assert.Equal(rows.Count - 1, rows.Count(r => r["status"] == "Installed"));
        var write = Assert.Single((await WritesAsync(p)).OrderByDescending(a => a.CreatedAt).Take((await WritesAsync(p)).Count - written));
        // Only the device whose status changed, not the others on the list.
        Assert.Equal(new() { [deviceName!] = "status: Installed" }, Json.Read<Dictionary<string, string?>>(write.Before!));
        Assert.Equal(new() { [deviceName!] = "status: Not reported since 2026-11-03" }, Json.Read<Dictionary<string, string?>>(write.After!));

        // Written once, not in every run.
        await p.RunAsync();
        Assert.Equal(written + 1, (await WritesAsync(p)).Count);

        // Reported again at the next merge: the mark goes in both lists.
        await p.QueryAsync(db => db.Devices.Where(d => d.Id == device.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.Dirty, true)));
        await p.RunAsync();
        Assert.All(p.Topdesk.GetGrid(asset, OnSoftware), r => Assert.Equal("Installed", r["status"]));
        Assert.Equal("Installed", p.Topdesk.GetGrid(device.TopdeskAssetId, FakeTopdeskClient.SoftwareGridField).First(r => r["product"] == product)["status"]);
    }

    [Fact]
    public async Task A_first_miss_marks_the_software_on_the_device()
    {
        await using var p = await StartAsync();
        var device = await p.QueryAsync(db => db.SourceRecords.Where(r => r.Source == "PushAgent" && r.DeviceId != null && !r.IsDeleted && !r.IsWeakLink && r.SupersededBy == null
                && db.Devices.Any(d => d.Id == r.DeviceId && d.SoftwareGridHash != null && !d.TopdeskArchived && !d.IgnoreDynamicSync)).OrderByDescending(r => r.LastSeenAt)
            .Join(db.Devices, r => r.DeviceId, d => d.Id, (r, d) => d).FirstAsync());
        var gone = new SoftwareProductEntity { Id = Guid.CreateVersion7(), ProductKey = "name:test|gone tool", DisplayName = "Gone Tool", CreatedAt = DateTimeOffset.UtcNow };
        var version = new SoftwareVersionEntity { Id = Guid.CreateVersion7(), ProductId = gone.Id, Version = "1.0", SourcesCsv = "PushAgent", CreatedAt = DateTimeOffset.UtcNow };
        await p.QueryAsync(async db =>
        {
            db.SoftwareProducts.Add(gone);
            db.SoftwareVersions.Add(version);
            db.DeviceSoftware.Add(new DeviceSoftwareEntity { DeviceId = device.Id, VersionId = version.Id, Source = "PushAgent", LastSeenAt = DateTimeOffset.UtcNow.AddDays(-1) });
            await db.Devices.Where(d => d.Id == device.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.Dirty, true));
            return await db.SaveChangesAsync();
        });
        await p.RunAsync();
        var row = Assert.Single(p.Topdesk.GetGrid(device.TopdeskAssetId, FakeTopdeskClient.SoftwareGridField), r => r["product"] == "Gone Tool");
        Assert.StartsWith("Not reported since 20", row["status"]);
    }

    [Fact]
    public async Task A_status_column_added_later_is_filled_on_every_software_asset()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        p.Topdesk.GridColumns[OnSoftware] = ["device", "hostname", "source", "last_seen"];
        await p.RunAsync();
        await p.RunAsync();
        var assets = await p.QueryAsync(db => db.SoftwareVersions.Where(v => v.InstallCount > 0 && v.TopdeskAssetId != null).Select(v => v.TopdeskAssetId!).ToListAsync());
        Assert.NotEmpty(assets);
        Assert.All(assets, a => Assert.DoesNotContain("status", p.Topdesk.GetGrid(a, OnSoftware)[0].Keys));

        p.Topdesk.GridColumns[OnSoftware].Add("status");
        await p.RunAsync();
        Assert.All(assets, a => Assert.All(p.Topdesk.GetGrid(a, OnSoftware), r => Assert.Equal("Installed", r["status"])));
    }
}
