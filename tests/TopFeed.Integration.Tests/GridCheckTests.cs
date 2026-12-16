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
        Assert.Contains($"{deviceName} (not reported since 2026-11-03)", write.After ?? "");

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
