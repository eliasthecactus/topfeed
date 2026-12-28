using TopFeed.Core.Matching;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Explore;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using TopFeed.Infrastructure.Topdesk;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace TopFeed.Integration.Tests;

/// <summary>The drives of a device: from the agent's payload to the list in TOPdesk and Explore.</summary>
[Collection("pipeline")]
public sealed class DrivesTests
{
    private static readonly System.Text.Json.JsonSerializerOptions AgentJson = new()
    { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower, PropertyNameCaseInsensitive = true };

    private static PushPayload Payload(string disks, string isVirtual = "false") => System.Text.Json.JsonSerializer.Deserialize<PushPayload>($$"""
        {"schema_version":"1.0","agent_id":"{{Guid.NewGuid()}}","collected_at":"{{DateTimeOffset.UtcNow.AddMinutes(-5):O}}","hostname":"DRV-01","is_virtual":{{isVirtual}},"hardware":{"disks":{{disks}} } }
        """, AgentJson)!;

    [Fact]
    public void Drives_of_the_agent_are_read_with_their_volumes_and_of_an_older_agent_without()
    {
        const string disks = """
            [{"name":"Disk 0","model":"A","size_gb":476,"type":"nvme","volumes":[{"name":"C:","size_mb":486400,"used_mb":307200,"encrypted":true},null,{"name":null}]},
             {"name":"Disk 1","model":"B","size_gb":932,"type":"hdd","volumes":null}]
            """;
        var payload = Payload(disks);
        Assert.Empty(PushIngest.Validate(payload));
        var record = PushIngest.ToRecord(payload, DateTimeOffset.UtcNow);
        Assert.Equal("1408", record.Field(FieldKeys.DiskTotalGb)); // the total stays what it was
        Assert.Equal([("Disk 0", "NVMe", 63, "Yes"), ("Disk 1", "HDD", null, null)], record.Drives!.Select(d => (d.Name, d.Type, d.UsedPercent, d.Encryption)));
        Assert.All(PushIngest.ToRecord(Payload(disks, "true"), DateTimeOffset.UtcNow).Drives!, d => Assert.Equal("Virtual", d.Type));

        var old = PushIngest.ToRecord(Payload("""[{"model":"A","size_gb":476,"type":"ssd"},{"model":"B","size_gb":10}]"""), DateTimeOffset.UtcNow);
        Assert.Equal(["Disk 0", "Disk 1"], old.Drives!.Select(d => d.Name));
        Assert.Null(PushIngest.ToRecord(Payload("null"), DateTimeOffset.UtcNow).Drives);
        Assert.Contains("Hardware.Disks[0].Volumes[0].Name", PushIngest.Validate(Payload($$"""[{"volumes":[{"name":"{{new string('x', 261)}}"}]}]""")).Keys);
    }

    [Fact]
    public async Task Stored_drives_keep_what_could_not_be_read_and_a_small_change_of_the_used_space_is_no_change()
    {
        await using var p = await Pipeline.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        async Task<(IReadOnlyList<Drive>? Drives, int Changed)> StoreAsync(IReadOnlyList<Drive>? drives, params string[] unread)
        {
            var r = new SourceRecord { Source = SourceKind.VCenter, RecordId = "vm", LastSeen = now, Ids = new Identifiers { Hostname = "drv-vm" }, Drives = drives, UnreadFields = unread };
            var stats = await p.QueryAsync(async db => await RecordStore.UpsertAsync(db, "vc-x", [r], true, true, new MatchSettings(), now, default));
            var json = await p.QueryAsync(db => db.SourceRecords.AsNoTracking().Where(x => x.IntegrationId == "vc-x").Select(x => x.NormalizedJson).SingleAsync());
            return (Json.Read<SourceRecord>(json).Drives, stats.Changed);
        }
        static IReadOnlyList<Drive> Used(int percent) => [new("Hard disk 1", SizeGb: 100, Volumes: [new("/", 1000, percent * 10)])];

        Assert.Equal(60, (await StoreAsync(Used(61))).Drives![0].UsedStep);
        var same = await StoreAsync(Used(63));
        Assert.Equal((60, 63, 0), (same.Drives![0].UsedStep, same.Drives[0].UsedPercent, same.Changed)); // the exact value is there all the same
        var next = await StoreAsync(Used(64));
        Assert.Equal((65, 1), (next.Drives![0].UsedStep, next.Changed));

        var off = await StoreAsync([new("Hard disk 1", SizeGb: 100)], SourceRecord.UnreadDriveVolumes);
        Assert.Equal((65, 64, 0), (off.Drives![0].UsedStep, off.Drives[0].UsedPercent, off.Changed));
        Assert.Equal((65, 0), ((await StoreAsync(null, SourceRecord.UnreadDrives)).Drives![0].UsedStep, 0));
        Assert.Null((await StoreAsync(null)).Drives);
    }

    [Fact]
    public async Task Drives_are_listed_on_the_asset_and_written_again_only_when_the_used_space_moves_a_step()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var settings = p.Services.GetRequiredService<SettingsStore>();
        await settings.SetAsync(SettingKeys.TopdeskMapping, await settings.MappingAsync() with { DrivesGridFieldId = FakeTopdeskClient.DrivesGridField }, "test");
        await p.RunAsync();

        Task<int> WritesAsync() => p.QueryAsync(db => db.PlannedActions.CountAsync(a => a.Kind == "TopdeskDrivesGrid" && a.Status == "Executed"));
        var devices = await p.QueryAsync(db => db.Devices.AsNoTracking().Where(d => d.DrivesGridHash != null).OrderBy(d => d.Id).ToListAsync());
        Assert.NotEmpty(devices);
        Assert.Equal(devices.Count, await WritesAsync());
        Assert.All(devices, d => Assert.All(p.Topdesk.GetGrid(d.TopdeskAssetId, FakeTopdeskClient.DrivesGridField), row =>
        {
            Assert.Matches("^([0-9]{1,2}[05]|[05]) %$", row["used"]!);
            Assert.Equal("Push agent", row["source"]);
        }));
        // Two drives, the first with room for the 10 % more below: some demo drives are nearly full, and the order of the devices is random.
        var two = devices.First(d => p.Topdesk.GetGrid(d.TopdeskAssetId, FakeTopdeskClient.DrivesGridField) is { Count: 2 } rows && int.Parse(rows[0]["used"]!.Split(' ')[0]) <= 80);
        Assert.Equal([("Disk 0", "Yes"), ("Disk 1", "No")], p.Topdesk.GetGrid(two.TopdeskAssetId, FakeTopdeskClient.DrivesGridField).Select(r => (r["drive"]!, r["encrypted"]!)));

        var written = await WritesAsync();
        await p.RunAsync();
        Assert.Equal(written, await WritesAsync());

        // The agent reports again: first 1 % more, then 10 % more. The demo agents would put their own values back.
        await p.QueryAsync(db => db.Integrations.Where(i => i.Id == "push-agent").ExecuteUpdateAsync(x => x.SetProperty(i => i.Enabled, false)));
        async Task ReportAsync(int more)
        {
            await p.QueryAsync(async db =>
            {
                var e = await db.SourceRecords.AsNoTracking().SingleAsync(r => r.DeviceId == two.Id && r.Source == "PushAgent" && !r.IsDeleted && r.SupersededBy == null);
                var r = SourceRecordJson.Read(e.NormalizedJson, await db.SourceRecordSoftware.Where(s => s.Id == e.Id).Select(s => s.SoftwareJson).FirstOrDefaultAsync());
                var v = r.Drives![0].Volumes![0];
                var used = (r.Drives[0].UsedStep!.Value + more) * v.SizeMb / 100;
                r = r with { Drives = [r.Drives[0] with { Volumes = [v with { UsedMb = used }] }, .. r.Drives.Skip(1)] };
                return await RecordStore.UpsertAsync(db, e.IntegrationId, [r], false, true, new MatchSettings(), DateTimeOffset.UtcNow, default);
            });
            await p.RunAsync();
        }
        string Used() => p.Topdesk.GetGrid(two.TopdeskAssetId, FakeTopdeskClient.DrivesGridField)[0]["used"]!;
        var before = Used();
        await ReportAsync(1);
        Assert.Equal((written, before), (await WritesAsync(), Used()));
        await ReportAsync(10);
        Assert.Equal((written + 1, $"{int.Parse(before.Split(' ')[0]) + 10} %"), (await WritesAsync(), Used()));
    }

    [Fact]
    public async Task The_system_drive_is_a_value_of_its_own_in_steps()
    {
        await using var p = await Pipeline.CreateAsync();
        // Midday: a record last seen on another day counts as changed, and one is stored an hour later below.
        var now = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        async Task<(string? Value, DateTimeOffset? At, int Changed)> StoreAsync(DateTimeOffset? seen, IReadOnlyList<Drive>? drives, params string[] unread)
        {
            var r = new SourceRecord { Source = SourceKind.VCenter, RecordId = "vm", LastSeen = seen, Ids = new Identifiers { Hostname = "drv-vm" }, Drives = drives, UnreadFields = unread };
            var stats = await p.QueryAsync(async db => await RecordStore.UpsertAsync(db, "vc-x", [r], true, true, new MatchSettings(), now, default));
            var json = await p.QueryAsync(db => db.SourceRecords.AsNoTracking().Where(x => x.IntegrationId == "vc-x").Select(x => x.NormalizedJson).SingleAsync());
            var value = Json.Read<SourceRecord>(json).Fields.GetValueOrDefault(FieldKeys.SystemDriveUsed);
            return (value?.Value, value?.SourceUpdatedAt, stats.Changed);
        }
        // The other volume fills the drive: only the system volume counts.
        static IReadOnlyList<Drive> Used(int percent) => [new("Hard disk 1", SizeGb: 100, Volumes: [new("D:", 9000, 9000), new("C:", 1000, percent * 10)])];

        Assert.Equal(("60", now), ((await StoreAsync(now, Used(61))) is var a ? (a.Value, a.At) : default));
        Assert.Equal(("60", 0), ((await StoreAsync(now, Used(63))) is var b ? (b.Value, b.Changed) : default));
        Assert.Equal(("65", 1), ((await StoreAsync(now, Used(64))) is var c ? (c.Value, c.Changed) : default));
        // Off: the value stays, with the date it was read at.
        var off = await StoreAsync(now.AddHours(1), [new("Hard disk 1", SizeGb: 100)], SourceRecord.UnreadDriveVolumes);
        Assert.Equal(("65", now, 0), off);
        // No volumes and none unread: the source does not know it (any more).
        Assert.Null((await StoreAsync(now, [new("Hard disk 1", SizeGb: 100)])).Value);
    }

    [Fact]
    public async Task The_system_drive_is_written_to_a_mapped_topdesk_field_only_when_it_moves_a_step()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var settings = p.Services.GetRequiredService<SettingsStore>();
        var mapping = await settings.MappingAsync();
        await settings.SetAsync(SettingKeys.TopdeskMapping, mapping with
        {
            HardwareTemplates = mapping.HardwareTemplates.Select(t => t with { Fields = [.. t.Fields, new(FieldKeys.SystemDriveUsed, "system_drive_used")] }).ToList(),
        }, "test");
        await p.RunAsync();
        await p.RunAsync();

        async Task<string?> WrittenAsync(string assetId) => (await p.Topdesk.GetAssetAsync(assetId, default))!.Fields.GetValueOrDefault("system_drive_used");
        Task<int> WritesAsync() => p.QueryAsync(db => db.PlannedActions.CountAsync(a => a.Kind == "TopdeskFieldUpdate" && a.Status == "Executed"));
        var agents = await p.QueryAsync(db => (from r in db.SourceRecords.AsNoTracking()
                                               join d in db.Devices on r.DeviceId equals d.Id
                                               where r.Source == "PushAgent" && !r.IsDeleted && r.SupersededBy == null && !r.IdentityUnstable
                                                   && !d.TopdeskArchived && !d.IgnoreDynamicSync && d.ActivityState == "active"
                                               orderby d.Id
                                               select new { d.Id, d.TopdeskAssetId, r.NormalizedJson }).ToListAsync());
        Assert.NotEmpty(agents);
        foreach (var a in agents)
        {
            var used = DriveList.SystemVolume(Json.Read<SourceRecord>(a.NormalizedJson).Drives)!.UsedPercent!.Value;
            Assert.Equal(DriveList.Step(used, null).ToString(), await WrittenAsync(a.TopdeskAssetId));
        }

        // The agent of one device reports again. The demo agents would put their own values back.
        var one = agents.First(a => DriveList.SystemVolume(Json.Read<SourceRecord>(a.NormalizedJson).Drives)!.UsedPercent < 80);
        await p.QueryAsync(db => db.Integrations.Where(i => i.Id == "push-agent").ExecuteUpdateAsync(x => x.SetProperty(i => i.Enabled, false)));
        var before = int.Parse((await WrittenAsync(one.TopdeskAssetId))!);
        async Task ReportAsync(int percent)
        {
            await p.QueryAsync(async db =>
            {
                var e = await db.SourceRecords.AsNoTracking().SingleAsync(r => r.DeviceId == one.Id && r.Source == "PushAgent" && !r.IsDeleted && r.SupersededBy == null);
                var r = SourceRecordJson.Read(e.NormalizedJson, await db.SourceRecordSoftware.Where(s => s.Id == e.Id).Select(s => s.SoftwareJson).FirstOrDefaultAsync());
                var v = r.Drives![0].Volumes![0];
                r = r with
                {
                    Fields = r.Fields.Where(f => f.Key != FieldKeys.SystemDriveUsed).ToDictionary(f => f.Key, f => f.Value), // an agent does not send it
                    Drives = [r.Drives[0] with { Volumes = [v with { UsedMb = percent * v.SizeMb / 100 }] }, .. r.Drives.Skip(1)],
                };
                return await RecordStore.UpsertAsync(db, e.IntegrationId, [r], false, true, new MatchSettings(), DateTimeOffset.UtcNow, default);
            });
            await p.RunAsync();
        }
        var writes = await WritesAsync();
        await ReportAsync(before + 2);
        Assert.Equal((writes, before.ToString()), (await WritesAsync(), await WrittenAsync(one.TopdeskAssetId)));
        await ReportAsync(before + 10);
        Assert.Equal((writes + 1, (before + 10).ToString()), (await WritesAsync(), await WrittenAsync(one.TopdeskAssetId)));
    }

    [Fact]
    public async Task Explore_finds_full_and_unencrypted_drives()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var mapping = await p.Services.GetRequiredService<SettingsStore>().MappingAsync();
        var data = await p.QueryAsync(db => ExploreLoader.LoadAsync(db, mapping, new Dictionary<string, (string, string)>(), s => s, DateTimeOffset.UtcNow, CancellationToken.None));
        List<ExploreDevice> Find(string field, ExploreOp op, string value)
        {
            var result = ExploreEngine.Run(data, new ExploreQuery { Filters = [new ExploreFilter(field, op, [value])] }, DateTimeOffset.UtcNow);
            return result.Rows.Select(r => data.Devices.Single(d => d.Id == r.DeviceId)).ToList();
        }
        var full = Find(ExploreFields.FullestVolume, ExploreOp.GreaterOrEqual, "90");
        Assert.NotEmpty(full);
        Assert.All(full, d => Assert.Contains(d.Drives, x => x.UsedPercent >= 90));
        // The demo fills the system drive, never the second one.
        Assert.Equal(full.Select(d => d.Id).Order(), Find(ExploreFields.SystemDriveUsed, ExploreOp.GreaterOrEqual, "90").Select(d => d.Id).Order());
        var partly = Find(ExploreFields.DrivesEncrypted, ExploreOp.Is, "Partly");
        Assert.NotEmpty(partly);
        Assert.All(partly, d => Assert.Equal("2", ExploreEngine.DeviceValue(d, ExploreFields.DriveCount)));
        Assert.Contains("ST1000LM035 HDD 932 GB", ExploreEngine.DeviceValue(partly[0], ExploreFields.Drives));
        Assert.Equal(partly.Select(d => d.Id).Order(), Find(ExploreFields.Drives, ExploreOp.Contains, "HDD").Select(d => d.Id).Order());
    }
}
