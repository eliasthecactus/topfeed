using TopFeed.Core.Alerts;
using TopFeed.Core.DryRun;
using TopFeed.Core.Model;
using TopFeed.Core.Transformation;
using TopFeed.Infrastructure.Fake;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using TopFeed.Infrastructure.Topdesk;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace TopFeed.Integration.Tests;

/// <summary>Findings of the external review in the sync pipeline (value rules, reconcile, software, review, alerts).</summary>
[Collection("pipeline")]
public sealed class ExternalReviewSyncTests
{
    private static readonly ValueRule BuildFromVersion = new()
    {
        Name = "Build from version", Source = SourceKind.PushAgent, Field = FieldKeys.OsVersion, Target = FieldKeys.OsBuild,
        Steps = [new ValueStep { Kind = ValueStepKind.Extract, Pattern = @"^\d+\.\d+\.(\d+)" }],
    };

    // ---------------------------------------------------------------- F1

    [Fact]
    public async Task Reapplying_unchanged_value_rules_rewrites_nothing()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var now = DateTimeOffset.UtcNow;
        Task<Dictionary<Guid, uint>> Versions() => p.QueryAsync(db => db.Database
            .SqlQuery<RowVersion>($"select id as \"Id\", xmin::text::bigint as \"Xmin\" from source_records")
            .ToDictionaryAsync(r => r.Id, r => (uint)r.Xmin));

        // PostgreSQL reformats jsonb, so the stored text is not what the serializer writes: comparing text never matches.
        var stored = await p.QueryAsync(db => db.SourceRecords.AsNoTracking().Where(r => !r.IsDeleted).Select(r => r.NormalizedJson).ToListAsync());
        Assert.Contains(stored, json => json != Json.Write(Json.Read<SourceRecord>(json)));

        // No rules, as at the last pull: nothing changes, no row is written, no device is marked.
        var before = await Versions();
        Assert.Equal(0, await p.QueryAsync(db => ValueRuleService.ReapplyAsync(db, [], now, default)));
        Assert.Equal(before, await Versions());
        Assert.False(await p.QueryAsync(db => db.Devices.AnyAsync(d => d.Dirty)));

        // A rule changes the records it applies to, once. The second pass with the same rules changes nothing.
        var changed = await p.QueryAsync(db => ValueRuleService.ReapplyAsync(db, [BuildFromVersion], now, default));
        Assert.True(changed > 0);
        Assert.True(changed < before.Count);
        var afterRule = await Versions();
        Assert.Equal(changed, afterRule.Count(kv => before[kv.Key] != kv.Value));
        await p.QueryAsync(db => db.Devices.ExecuteUpdateAsync(s => s.SetProperty(d => d.Dirty, false)));
        Assert.Equal(0, await p.QueryAsync(db => ValueRuleService.ReapplyAsync(db, [BuildFromVersion], now, default)));
        Assert.Equal(afterRule, await Versions());
        Assert.False(await p.QueryAsync(db => db.Devices.AnyAsync(d => d.Dirty)));

        // Saving the Fields page with the rules unchanged (another field of the page edited) marks no device either.
        var settings = p.Services.GetRequiredService<SettingsStore>();
        await settings.SetAsync(SettingKeys.Fields, new FieldsConfig { ValueRules = [BuildFromVersion] }, "test");
        await settings.SetAsync(SettingKeys.Fields, new FieldsConfig
        {
            ValueRules = [BuildFromVersion], CustomFields = [new CustomField { Key = "risk_score", Name = "Risk score" }],
        }, "test");
        Assert.Equal(afterRule, await Versions());
        Assert.False(await p.QueryAsync(db => db.Devices.AnyAsync(d => d.Dirty)));
    }

    // ---------------------------------------------------------------- F2

    [Fact]
    public async Task A_device_in_a_template_without_a_usable_key_is_finished_without_field_writes()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var settings = p.Services.GetRequiredService<SettingsStore>();
        var mapping = await settings.MappingAsync();
        // The asset is read (the template's reference resolves), but no mapping template can be found by its key.
        var broken = mapping.HardwareTemplates.First(t => t.Key == "computer");
        await settings.SetAsync(SettingKeys.TopdeskMapping, mapping with
        {
            HardwareTemplates = mapping.HardwareTemplates.Select(t => t == broken ? t with { Key = "" } : t).ToList(),
        }, "test");

        await p.RunAsync();
        var devices = await p.QueryAsync(db => db.Devices.AsNoTracking().Where(d => d.TopdeskReadAt != null && d.TemplateKey == "").ToListAsync());
        Assert.NotEmpty(devices);
        Assert.All(devices, d => Assert.False(d.Dirty, d.DirtyReason));
        var ids = devices.Select(d => d.Id).ToList();
        var assets = devices.Select(d => d.TopdeskAssetId).ToHashSet();
        // Merged and with their software, but nothing was written to their assets.
        Assert.All(devices, d => Assert.NotNull(d.MergedJson));
        Assert.True(await p.QueryAsync(db => db.DeviceSoftware.AnyAsync(s => ids.Contains(s.DeviceId))));
        Assert.DoesNotContain(p.Topdesk.Writes, w => assets.Contains(w.Target));
        // The next run has nothing left to do for them.
        Assert.Contains("Devices merged: 0", (await p.RunAsync()).Summary);
    }

    /// <summary>Makes the stored copy of a field TopFeed wrote stale: the stored value and the note of the write are gone.</summary>
    private static async Task<(Guid DeviceId, string AssetId, string Field)> MakeStoredCopyStaleAsync(Pipeline p, int skip)
    {
        await using var db = await p.DbFactory.CreateDbContextAsync();
        var pushed = await db.PushedState.Where(x => x.Value != null && x.Value != "").OrderBy(x => x.TopdeskAssetId).ThenBy(x => x.FieldId)
            .Select(x => x.TopdeskAssetId).Distinct().OrderBy(x => x).Skip(skip).FirstAsync();
        var row = await db.PushedState.Where(x => x.TopdeskAssetId == pushed && x.Value != null && x.Value != "").OrderBy(x => x.FieldId).FirstAsync();
        var device = await db.Devices.SingleAsync(d => d.TopdeskAssetId == pushed);
        var fields = Json.Read<Dictionary<string, string?>>(device.TopdeskFieldsJson!);
        fields.Remove(row.FieldId);
        device.TopdeskFieldsJson = Json.Write(fields);
        device.Dirty = true;
        db.PushedState.Remove(row);
        await db.SaveChangesAsync();
        return (device.Id, device.TopdeskAssetId, row.FieldId);
    }

    [Fact]
    public async Task With_incremental_reads_a_stale_stored_asset_is_refreshed_by_the_check_before_the_write()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        p.Configuration["Topdesk:IncrementalReads"] = "true";
        // The delta read returns nothing: the assets differ from their stored copies without a newer modification date.
        p.TopdeskOverride = new HookedTopdesk(p.Topdesk) { HideDelta = true };
        await p.RunAsync();
        var mapping = await p.Services.GetRequiredService<SettingsStore>().MappingAsync();

        var changed = await MakeStoredCopyStaleAsync(p, 0);
        var ignored = await MakeStoredCopyStaleAsync(p, 1);
        await p.Topdesk.UpdateAssetAsync(ignored.AssetId, new Dictionary<string, string?> { [mapping.IgnoreFieldId] = "true" }, default);
        var writes = p.Topdesk.Writes.Count;

        // The plan (write the field) is not what the asset needs: nothing is written, and the stored copy is brought up to date.
        var first = await p.Orchestrator.RunAsync("scheduled");
        Assert.Contains("TOPdesk incremental read: 0 returned", first.Summary);
        Assert.Equal("partial", first.Status);
        // (The ignored device leaves the software lists at once, so those are written.)
        Assert.DoesNotContain(p.Topdesk.Writes.Skip(writes), w => w.Target.StartsWith(changed.AssetId) || w.Target.StartsWith(ignored.AssetId));
        var live = (await p.Topdesk.GetAssetAsync(changed.AssetId, default))!.Fields[changed.Field];
        var device = await p.QueryAsync(db => db.Devices.AsNoTracking().SingleAsync(d => d.Id == changed.DeviceId));
        Assert.True(device.Dirty);
        Assert.Equal(live, Json.Read<Dictionary<string, string?>>(device.TopdeskFieldsJson!).GetValueOrDefault(changed.Field));
        Assert.True((await p.QueryAsync(db => db.Devices.AsNoTracking().SingleAsync(d => d.Id == ignored.DeviceId))).IgnoreDynamicSync);

        // The next incremental run plans against the current values: nothing fails any more, nothing stays marked.
        var second = await p.Orchestrator.RunAsync("scheduled");
        Assert.Contains("TOPdesk incremental read: 0 returned", second.Summary);
        Assert.Equal("ok", second.Status);
        Assert.Contains("0 failed", second.Summary);
        Assert.False(await p.QueryAsync(db => db.Devices.AnyAsync(d => d.Dirty)));
        Assert.False(await p.QueryAsync(db => db.PendingChanges.AnyAsync(c => c.DeviceId == changed.DeviceId || c.DeviceId == ignored.DeviceId)));
        Assert.Contains("Devices merged: 0", (await p.Orchestrator.RunAsync("scheduled")).Summary);
    }

    [Fact]
    public async Task With_incremental_reads_an_asset_that_is_gone_at_the_write_makes_the_next_read_a_full_one()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        p.Configuration["Topdesk:IncrementalReads"] = "true";
        p.TopdeskOverride = new HookedTopdesk(p.Topdesk) { HideDelta = true };
        await p.RunAsync();
        var gone = await MakeStoredCopyStaleAsync(p, 0);
        Assert.True(p.Topdesk.RemoveAsset(gone.AssetId));

        var first = await p.Orchestrator.RunAsync("scheduled");
        Assert.Contains("incremental read", first.Summary);
        Assert.Equal("partial", first.Status);
        // Only a full read can tell that the asset is gone: the next scheduled run is one, and the device leaves the inventory.
        var second = await p.Orchestrator.RunAsync("scheduled");
        Assert.DoesNotContain("incremental read", second.Summary);
        Assert.Null(await p.QueryAsync(db => db.Devices.Where(d => d.Id == gone.DeviceId).Select(d => d.TopdeskReadAt).SingleAsync()));
        Assert.False(await p.QueryAsync(db => db.Devices.AnyAsync(d => d.Dirty)));
        Assert.Contains("incremental read", (await p.Orchestrator.RunAsync("scheduled")).Summary);
    }

    // ---------------------------------------------------------------- F3

    private static async Task<Guid> AddInstallAsync(Pipeline p, Guid deviceId, string source)
    {
        await using var db = await p.DbFactory.CreateDbContextAsync();
        var now = DateTimeOffset.UtcNow;
        var product = new SoftwareProductEntity { Id = Guid.CreateVersion7(), ProductKey = "name:test|ghost tool " + Guid.NewGuid().ToString("N"), DisplayName = "Ghost Tool", CreatedAt = now };
        var version = new SoftwareVersionEntity { Id = Guid.CreateVersion7(), ProductId = product.Id, Version = "1.0", SourcesCsv = source, CreatedAt = now };
        db.SoftwareProducts.Add(product);
        db.SoftwareVersions.Add(version);
        db.DeviceSoftware.Add(new DeviceSoftwareEntity { DeviceId = deviceId, VersionId = version.Id, Source = source, LastSeenAt = now.AddDays(-30) });
        await db.SaveChangesAsync();
        return version.Id;
    }

    private static Task MarkDirtyAsync(Pipeline p, Guid deviceId) =>
        p.QueryAsync(db => db.Devices.Where(d => d.Id == deviceId).ExecuteUpdateAsync(s => s.SetProperty(d => d.Dirty, true)));

    [Fact]
    public async Task A_missing_installation_is_counted_per_report_not_per_merge()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        // A device whose software comes from one complete report (the demo push agent reports the same inventory in every run).
        var record = await p.QueryAsync(db => db.SourceRecords.AsNoTracking()
            .Where(r => r.Source == "PushAgent" && r.DeviceId != null && !r.IsDeleted && !r.IsWeakLink && r.SupersededBy == null && r.LastSeenAt != null
                        && db.DeviceSoftware.Any(s => s.DeviceId == r.DeviceId))
            .OrderByDescending(r => r.LastSeenAt).FirstAsync());
        var deviceId = record.DeviceId!.Value;
        var versionId = await AddInstallAsync(p, deviceId, "PushAgent");
        Task<DeviceSoftwareEntity?> Row() => p.QueryAsync(db => db.DeviceSoftware.AsNoTracking().SingleOrDefaultAsync(s => s.DeviceId == deviceId && s.VersionId == versionId));

        await MarkDirtyAsync(p, deviceId);
        await p.RunAsync();
        Assert.Equal(1, (await Row())!.MissingCount);
        Assert.NotNull((await Row())!.MissingSince);

        // Merged again and again (the daily re-merge, a change in another source) without a newer report: still one report.
        for (var i = 0; i < 3; i++)
        {
            await MarkDirtyAsync(p, deviceId);
            await p.RunAsync();
        }
        Assert.Equal(1, (await Row())!.MissingCount);

        // Eight days on and without a newer report the installation stays.
        var lastReport = (await p.QueryAsync(db => db.SourceRecords.AsNoTracking().SingleAsync(r => r.Id == record.Id))).LastSeenAt!.Value;
        await p.QueryAsync(db => db.DeviceSoftware.Where(s => s.DeviceId == deviceId && s.VersionId == versionId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.MissingSince, lastReport.AddMinutes(1) < DateTimeOffset.UtcNow.AddDays(-8) ? lastReport.AddMinutes(1) : DateTimeOffset.UtcNow.AddDays(-8))));
        if (lastReport < DateTimeOffset.UtcNow.AddDays(-8))
        {
            await MarkDirtyAsync(p, deviceId);
            await p.RunAsync();
            Assert.NotNull(await Row());
        }

        // A report made after the installation was first missed is the second one: with the seven days over, it goes.
        await p.QueryAsync(db => db.DeviceSoftware.Where(s => s.DeviceId == deviceId && s.VersionId == versionId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.MissingSince, lastReport.AddDays(-8))));
        await MarkDirtyAsync(p, deviceId);
        await p.RunAsync();
        Assert.Null(await Row());
    }

    [Fact]
    public async Task An_older_list_of_another_source_does_not_bring_back_the_version_before_an_update()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var importOn = Json.Write(new Dictionary<string, string> { ["includeSoftware"] = "true" });
        await p.QueryAsync(db => db.Integrations.Where(i => i.Id == "intune").ExecuteUpdateAsync(s => s.SetProperty(i => i.SettingsJson, importOn)));
        var pair = await p.QueryAsync(db => (from i in db.SourceRecords.AsNoTracking()
            join a in db.SourceRecords.AsNoTracking() on i.DeviceId equals a.DeviceId
            where i.Source == "Intune" && a.Source == "PushAgent" && i.DeviceId != null && !i.IsDeleted && !a.IsDeleted
                  && !i.IsWeakLink && !a.IsWeakLink && i.SupersededBy == null && a.SupersededBy == null && a.LastSeenAt != null && !i.IdentityUnstable && !a.IdentityUnstable
            orderby a.LastSeenAt descending
            select new { Intune = i.Id, Agent = a.Id, DeviceId = i.DeviceId!.Value, AgentSeen = a.LastSeenAt!.Value }).FirstAsync());
        async Task ReportAsync(string agentVersion, TimeSpan intuneLater)
        {
            // The agent knows the product by its MSI upgrade code, Intune by its name.
            var agent = Json.Write(new SoftwareReport([new SoftwareItem("Update Tool", agentVersion, "Update Vendor", UpgradeCode: "{11111111-2222-3333-4444-555555555555}")], true));
            var intune = Json.Write(new SoftwareReport([new SoftwareItem("Update Tool", "1.0", "Update Vendor")], true));
            await p.QueryAsync(db => db.Database.ExecuteSqlAsync($"UPDATE source_records SET software_json = {agent}::jsonb WHERE id = {pair.Agent}"));
            await p.QueryAsync(db => db.Database.ExecuteSqlAsync($"UPDATE source_records SET software_json = {intune}::jsonb WHERE id = {pair.Intune}"));
            await using var db = await p.DbFactory.CreateDbContextAsync();
            var e = await db.SourceRecords.SingleAsync(r => r.Id == pair.Intune);
            e.LastSeenAt = pair.AgentSeen + intuneLater;
            e.NormalizedJson = Json.Write(Json.Read<SourceRecord>(e.NormalizedJson) with { LastSeen = e.LastSeenAt });
            await db.SaveChangesAsync();
            await MarkDirtyAsync(p, pair.DeviceId);
            Assert.Equal("ok", (await p.Orchestrator.RunAsync("scheduled")).Status);
        }
        Task<List<string>> Installed() => p.QueryAsync(db => (from s in db.DeviceSoftware.AsNoTracking()
            join v in db.SoftwareVersions on s.VersionId equals v.Id
            join pr in db.SoftwareProducts on v.ProductId equals pr.Id
            where s.DeviceId == pair.DeviceId && pr.DisplayName == "Update Tool" orderby v.Version select v.Version).ToListAsync());

        await ReportAsync("1.0", TimeSpan.FromMinutes(20));
        Assert.Equal(["1.0"], await Installed());
        // The product is updated. Intune sees the device after the agent's report, with its list from before.
        await ReportAsync("2.0", TimeSpan.FromMinutes(20));
        Assert.Equal(["2.0"], await Installed());
        // The agent has not reported for three days while Intune has: now Intune's list is the one to go by.
        await ReportAsync("2.0", TimeSpan.FromDays(3));
        Assert.Equal(["1.0"], await Installed());
    }

    [Fact]
    public async Task Software_of_a_source_in_outage_is_not_counted_as_missing()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        // A device with a push agent report and a strongly linked Intune record. The demo Intune reports no software,
        // so its import is switched on and its record is given a complete report with one title of its own.
        var importOn = Json.Write(new Dictionary<string, string> { ["includeSoftware"] = "true" });
        await p.QueryAsync(db => db.Integrations.Where(i => i.Id == "intune").ExecuteUpdateAsync(s => s.SetProperty(i => i.SettingsJson, importOn)));
        var pair = await p.QueryAsync(db => (from i in db.SourceRecords.AsNoTracking()
            join a in db.SourceRecords.AsNoTracking() on i.DeviceId equals a.DeviceId
            where i.Source == "Intune" && a.Source == "PushAgent" && i.DeviceId != null && !i.IsDeleted && !a.IsDeleted
                  && !i.IsWeakLink && !a.IsWeakLink && i.SupersededBy == null && a.SupersededBy == null && a.LastSeenAt != null && !i.IdentityUnstable && !a.IdentityUnstable
            orderby a.LastSeenAt descending
            select new { Intune = i.Id, DeviceId = i.DeviceId!.Value, AgentSeen = a.LastSeenAt!.Value }).FirstAsync());
        async Task SetIntuneAsync(DateTimeOffset seen)
        {
            await using var db = await p.DbFactory.CreateDbContextAsync();
            var e = await db.SourceRecords.SingleAsync(r => r.Id == pair.Intune);
            var rec = Json.Read<SourceRecord>(e.NormalizedJson) with
            {
                LastSeen = seen, Software = new SoftwareReport([new SoftwareItem("Outage Tool", "1.0", "Outage Vendor")], IsComplete: true),
            };
            e.NormalizedJson = Json.Write(rec);
            e.LastSeenAt = seen;
            (await db.Devices.SingleAsync(d => d.Id == pair.DeviceId)).Dirty = true;
            await db.SaveChangesAsync();
        }
        Task SourceAsync(DateTimeOffset lastSuccess) => p.QueryAsync(db => db.Integrations.Where(i => i.Id == "intune").ExecuteUpdateAsync(s => s
            .SetProperty(i => i.LastRunAt, DateTimeOffset.UtcNow).SetProperty(i => i.LastSuccessAt, lastSuccess)));
        Task<DeviceSoftwareEntity?> Row() => p.QueryAsync(db => (from s in db.DeviceSoftware.AsNoTracking()
            join v in db.SoftwareVersions on s.VersionId equals v.Id
            join pr in db.SoftwareProducts on v.ProductId equals pr.Id
            where s.DeviceId == pair.DeviceId && pr.DisplayName == "Outage Tool" select s).SingleOrDefaultAsync());

        // Scheduled runs within the hour do not read the sources again, so the record stays as set here.
        await SetIntuneAsync(pair.AgentSeen);
        Assert.Equal("ok", (await p.Orchestrator.RunAsync("scheduled")).Status);
        Assert.Equal("Intune", (await Row())!.Source);

        // Intune is down for a day. Its report grows old next to the agent's, which does not list the title.
        await SetIntuneAsync(pair.AgentSeen.AddDays(-90));
        await SourceAsync(DateTimeOffset.UtcNow.AddDays(-1));
        Assert.Equal("ok", (await p.Orchestrator.RunAsync("scheduled")).Status);
        var kept = await Row();
        Assert.NotNull(kept);
        Assert.Null(kept.MissingSince);
        Assert.Equal(0, kept.MissingCount);

        // The same age with Intune being read: its report is stale, and the title starts to count as missing.
        await SourceAsync(DateTimeOffset.UtcNow);
        await MarkDirtyAsync(p, pair.DeviceId);
        Assert.Equal("ok", (await p.Orchestrator.RunAsync("scheduled")).Status);
        Assert.NotNull((await Row())!.MissingSince);
    }

    // ---------------------------------------------------------------- F4

    [Fact]
    public async Task The_review_of_an_empty_source_says_what_goes_and_the_records_go_after_the_deletion_guard()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var settings = p.Services.GetRequiredService<SettingsStore>();
        await p.RunAsync();
        Task<int> Active() => p.QueryAsync(db => db.SourceRecords.CountAsync(r => r.IntegrationId == "splashtop" && !r.IsDeleted));
        var records = await Active();
        var linked = await p.QueryAsync(db => db.SourceRecords.Where(r => r.IntegrationId == "splashtop" && !r.IsDeleted && r.DeviceId != null)
            .Select(r => r.DeviceId).Distinct().CountAsync());
        Assert.True(records > 0 && linked > 0);

        p.EmptySources.Add("splashtop");
        var held = await p.Orchestrator.RunAsync("manual");
        Assert.Contains("Writes paused", held.Summary);
        // The preview itself plans no removal (the records are still there), so the review states what approving costs.
        var review = await settings.GetAsync<WriteReview>(WriteReview.Setting);
        Assert.Contains($"splashtop ({records} records, {linked} linked devices)", review.Summary);
        Assert.Contains(review.Summary!, held.Summary);
        Assert.Equal(records, await Active());

        // Approved: the empty result is taken. The deletion guard keeps the records for one more run, then they go.
        await settings.ApproveAsync(review, "admin");
        var accepted = await p.Orchestrator.RunAsync("manual");
        Assert.Contains("splashtop: empty result accepted", accepted.Summary);
        Assert.Contains("deletion guard active", accepted.Summary);
        Assert.Equal(records, await Active());
        Assert.Null((await settings.GetAsync<WriteReview>(WriteReview.Setting)).Key);
        var removed = await p.Orchestrator.RunAsync("manual");
        Assert.Contains($"{records} deleted", removed.Summary);
        Assert.Equal(0, await Active());
        Assert.Null((await settings.GetAsync<WriteReview>(WriteReview.Setting)).Key);
    }

    [Fact]
    public async Task A_review_verdict_does_not_overwrite_an_approval_given_in_the_meantime()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var settings = p.Services.GetRequiredService<SettingsStore>();
        p.Configuration["Safety:Creates"] = "1";
        Assert.Equal("partial", (await p.Orchestrator.RunAsync("manual")).Status);
        // What a sync run read before its simulation.
        var prior = await settings.GetAsync<WriteReview>(WriteReview.Setting);
        Assert.NotNull(prior.Key);
        // Approved while the simulation runs.
        var approved = await settings.ApproveAsync(prior, "admin");

        // The run's verdict rests on the review as it was: it is not stored, the approval stays.
        Assert.False(await settings.TrySetReviewAsync(prior, prior with { Summary = "another plan", Creates = prior.Creates + 1 }, "scheduler"));
        Assert.Equal(approved, await settings.GetAsync<WriteReview>(WriteReview.Setting));
        // Derived from the stored one, it is stored. No stored review counts as the empty one.
        Assert.True(await settings.TrySetReviewAsync(approved, new WriteReview(), "scheduler"));
        Assert.Null((await settings.GetAsync<WriteReview>(WriteReview.Setting)).Key);
        await p.QueryAsync(db => db.Settings.Where(s => s.Key == WriteReview.Setting).ExecuteDeleteAsync());
        Assert.False(await settings.TrySetReviewAsync(prior, approved, "scheduler"));
        Assert.True(await settings.TrySetReviewAsync(new WriteReview(), prior, "scheduler"));
        Assert.Equal(prior, await settings.GetAsync<WriteReview>(WriteReview.Setting));
    }

    [Fact]
    public async Task Dry_run_switched_on_during_a_run_does_not_mark_an_agent_asset_as_created()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var settings = p.Services.GetRequiredService<SettingsStore>();
        var svc = p.Services.GetRequiredService<AgentEnrollmentService>();
        var hooked = new HookedTopdesk(p.Topdesk);
        p.TopdeskOverride = hooked;
        await p.RunAsync();
        var device = FakeFleet.Default.Devices.First(d => !d.InTopdesk && d.Serial is not null && d.SmbiosUuid is not null && d.Kind == FakeKind.Notebook);
        var agentId = Guid.NewGuid();
        var secret = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        await svc.EnrollAsync(new EnrollRequest(agentId, secret, device.Hostname, device.Serial, device.SmbiosUuid, device.Manufacturer, device.Model, device.OsName, "1.5.0"), null, "10.0.0.5");
        var auth = await svc.AuthenticateAsync(agentId.ToString(), secret);
        await svc.HoldPayloadAsync(auth.Enrollment!.Id, new PushPayload
        {
            AgentId = agentId, AgentVersion = "1.5.0", CollectedAt = DateTimeOffset.UtcNow, Hostname = device.Hostname, SerialNumber = device.Serial,
            SmbiosUuid = device.SmbiosUuid, Manufacturer = device.Manufacturer, Model = device.Model,
            Os = new PushOs("Windows", device.OsName, device.OsVersion, null), SoftwareInventoryComplete = false,
        });
        Assert.True((await svc.ApproveAsync(auth.Enrollment.Id, "admin", createAsset: true)).Ok);
        bool Created() => p.Topdesk.Writes.Any(w => w.Kind == "create" && string.Equals(w.Payload["@name"], device.Hostname, StringComparison.OrdinalIgnoreCase));
        Task<AgentEnrollmentEntity> Enrollment() => p.QueryAsync(db => db.AgentEnrollments.AsNoTracking().SingleAsync(x => x.Id == auth.Enrollment.Id));

        // The run starts live; dry run is switched on while it reads TOPdesk.
        hooked.OnTemplates = () => settings.SetAsync(SettingKeys.DryRun, new DryRunConfig { Global = true }, "admin");
        await p.Orchestrator.RunAsync("manual");
        Assert.Null(hooked.OnTemplates);
        Assert.False(Created());
        Assert.False((await Enrollment()).AssetCreated);
        var key = PendingSlot.AgentAsset(auth.Enrollment.Id).Key;
        Assert.Equal(1, await p.QueryAsync(db => db.PendingChanges.CountAsync(x => x.Key == key && x.Kind == "TopdeskAssetCreate")));

        // Live again: the asset is created after all.
        await settings.SetAsync(SettingKeys.DryRun, new DryRunConfig { Global = false }, "admin");
        await p.Orchestrator.RunAsync("manual");
        Assert.True(Created());
        Assert.True((await Enrollment()).AssetCreated);
        Assert.Equal(0, await p.QueryAsync(db => db.PendingChanges.CountAsync(x => x.Key == key)));
    }

    // ---------------------------------------------------------------- F5

    [Fact]
    public async Task A_record_in_an_identity_conflict_keeps_the_device_listed_but_its_values_do_not_count()
    {
        await using var p = await Pipeline.CreateAsync();
        var settings = p.Services.GetRequiredService<SettingsStore>();
        await p.RunAsync();
        var (rules, notifications, mapping) = (await settings.RulesAsync(), await settings.NotificationsAsync(), await settings.MappingAsync());
        var now = DateTimeOffset.UtcNow;
        // An active device in use, with an Intune record and without an alert about its activity.
        var inUse = rules.InUseStatuses.ToList();
        var record = await p.QueryAsync(db => (from r in db.SourceRecords.AsNoTracking()
            join d in db.Devices.AsNoTracking() on r.DeviceId equals d.Id
            where r.Source == "Intune" && !r.IsDeleted && !r.IsWeakLink && r.SupersededBy == null && !r.IsDisabled && !r.IsHidden
                  && d.ActivityState == "active" && d.TopdeskReadAt != null && !d.TopdeskArchived && !d.IgnoreDynamicSync && d.SuppressAlertsUntil == null
                  && d.TopdeskStatus != null && inUse.Contains(d.TopdeskStatus)
                  && !db.Alerts.Any(a => a.DeviceId == d.Id && (a.Type == "DeviceInactive" || a.Type == "GhostDevice"))
            orderby r.RecordId select r).FirstAsync());
        var key = $"inactive:{record.DeviceId}";
        Task<string?> Alert() => p.QueryAsync(db => db.Alerts.Where(a => a.DedupKey == key).Select(a => a.Status).SingleOrDefaultAsync());
        Task Evaluate() => p.QueryAsync(db => AlertService.EvaluateAsync(db, rules, notifications, mapping, now, default));

        // Disabled in Intune: the device counts as inactive.
        await p.QueryAsync(db => db.SourceRecords.Where(r => r.Id == record.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.IsDisabled, true)));
        await Evaluate();
        Assert.Contains(await Alert(), new[] { "open", "suppressed" });
        Assert.Equal("inactive", await p.QueryAsync(db => db.Devices.Where(d => d.Id == record.DeviceId).Select(d => d.ActivityState).SingleAsync()));

        // The same record in an open identity conflict may belong to another device: what it says is not taken for this one.
        await p.QueryAsync(db => db.SourceRecords.Where(r => r.Id == record.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.MatchOutcome, "Conflict")));
        await Evaluate();
        Assert.Equal("resolved", await Alert());
        Assert.Equal("active", await p.QueryAsync(db => db.Devices.Where(d => d.Id == record.DeviceId).Select(d => d.ActivityState).SingleAsync()));

        // A device whose only record is in a conflict is still in a source: it is not reported as "in no source".
        var only = await p.QueryAsync(db => db.Devices.AsNoTracking()
            .Where(d => d.TopdeskReadAt != null && db.SourceRecords.Count(r => r.DeviceId == d.Id && !r.IsDeleted) == 1)
            .OrderBy(d => d.TopdeskAssetId).Select(d => d.Id).FirstAsync());
        await p.QueryAsync(db => db.SourceRecords.Where(r => r.DeviceId == only).ExecuteUpdateAsync(s => s.SetProperty(r => r.MatchOutcome, "Conflict")));
        await Evaluate();
        Assert.NotEqual("orphan", await p.QueryAsync(db => db.Devices.Where(d => d.Id == only).Select(d => d.ActivityState).SingleAsync()));
    }

    // ---------------------------------------------------------------- F6

    [Fact]
    public async Task A_deleted_asset_leaves_no_mac_addresses_software_or_relations_but_one_out_of_scope_keeps_them()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var device = await p.QueryAsync(db => db.Devices.AsNoTracking()
            .Where(d => db.MacEntries.Any(m => m.DeviceId == d.Id) && db.DeviceSoftware.Any(s => s.DeviceId == d.Id))
            .OrderBy(d => d.TopdeskAssetId).Select(d => new { d.Id, d.TopdeskAssetId }).FirstAsync());
        // A host with virtual machines linked under it, and one of these machines.
        var host = await p.QueryAsync(db => db.Relations.AsNoTracking().Where(r => r.ParentDeviceId != null && r.ParentDeviceId != device.Id && r.ChildDeviceId != device.Id)
            .OrderBy(r => r.ChildDeviceId).Select(r => new { Parent = r.ParentDeviceId!.Value, Child = r.ChildDeviceId }).FirstAsync());
        var hostAsset = await p.QueryAsync(db => db.Devices.Where(d => d.Id == host.Parent).Select(d => d.TopdeskAssetId).SingleAsync());
        await p.QueryAsync(db => db.Relations.Where(r => r.ChildDeviceId == host.Child).ExecuteUpdateAsync(s => s.SetProperty(r => r.LinkedParentTopdeskId, hostAsset)));

        Assert.True(p.Topdesk.RemoveAsset(device.TopdeskAssetId));
        Assert.True(p.Topdesk.RemoveAsset(hostAsset));
        await p.RunAsync();
        Assert.False(await p.QueryAsync(db => db.MacEntries.AnyAsync(m => m.DeviceId == device.Id || m.DeviceId == host.Parent)));
        Assert.False(await p.QueryAsync(db => db.DeviceSoftware.AnyAsync(s => s.DeviceId == device.Id || s.DeviceId == host.Parent)));
        Assert.False(await p.QueryAsync(db => db.Relations.AnyAsync(r => r.ChildDeviceId == device.Id || r.ChildDeviceId == host.Parent)));
        var child = await p.QueryAsync(db => db.Relations.AsNoTracking().SingleAsync(r => r.ChildDeviceId == host.Child));
        Assert.NotEqual(host.Parent, child.ParentDeviceId);
        Assert.NotEqual(hostAsset, child.LinkedParentTopdeskId);

        // Devices that leave the scope with their template keep everything: they come back with their links.
        var settings = p.Services.GetRequiredService<SettingsStore>();
        var mapping = await settings.MappingAsync();
        var scoped = await p.QueryAsync(db => db.Devices.Where(d => d.TemplateKey == "computer" && d.TopdeskReadAt != null).Select(d => d.Id).ToListAsync());
        var macs = await p.QueryAsync(db => db.MacEntries.CountAsync(m => scoped.Contains(m.DeviceId)));
        var software = await p.QueryAsync(db => db.DeviceSoftware.CountAsync(s => scoped.Contains(s.DeviceId)));
        Assert.True(macs > 0 && software > 0);
        await settings.SetAsync(SettingKeys.TopdeskMapping, mapping with { HardwareTemplates = mapping.HardwareTemplates.Where(t => t.Key != "computer").ToList() }, "test");
        await p.Orchestrator.RunAsync("manual");
        Assert.Equal(scoped.Count, await p.QueryAsync(db => db.Devices.CountAsync(d => scoped.Contains(d.Id) && d.TopdeskReadAt == null)));
        Assert.Equal(macs, await p.QueryAsync(db => db.MacEntries.CountAsync(m => scoped.Contains(m.DeviceId))));
        Assert.Equal(software, await p.QueryAsync(db => db.DeviceSoftware.CountAsync(s => scoped.Contains(s.DeviceId))));
    }

    // ---------------------------------------------------------------- F7

    [Fact]
    public async Task Without_a_grid_field_no_software_device_list_is_written()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var settings = p.Services.GetRequiredService<SettingsStore>();
        await settings.SetAsync(SettingKeys.TopdeskMapping, await settings.MappingAsync() with { SoftwareGridFieldId = "" }, "test");
        var run = await p.RunAsync();
        Assert.Contains("0 failed", run.Summary);
        Assert.Contains("0 grids written", run.Summary);
        Assert.True(await p.QueryAsync(db => db.SoftwareVersions.AnyAsync(v => v.TopdeskAssetId != null)));
        var software = await p.QueryAsync(db => db.SoftwareVersions.Where(v => v.TopdeskAssetId != null).Select(v => v.TopdeskAssetId!).ToListAsync());
        Assert.DoesNotContain(p.Topdesk.Writes, w => w.Kind == "grid" && software.Any(id => w.Target.StartsWith(id + "/")));
        Assert.False(await p.QueryAsync(db => db.PendingChanges.AnyAsync(c => c.Kind == "TopdeskSoftwareGrid")));
    }

    [Fact]
    public async Task A_version_is_held_back_by_the_sources_that_report_it_now_not_by_one_that_once_did()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        // Published software whose installations all come from the push agent.
        var version = await p.QueryAsync(db => db.SoftwareVersions.AsNoTracking()
            .Where(v => v.TopdeskAssetId != null && v.InstallCount > 0 && db.DeviceSoftware.Where(s => s.VersionId == v.Id).All(s => s.Source == "PushAgent"))
            .OrderBy(v => v.Id).FirstAsync());
        // Once, Intune reported it too. Intune is in dry run now, and the list has to be written again.
        await p.QueryAsync(db => db.SoftwareVersions.Where(v => v.Id == version.Id).ExecuteUpdateAsync(s => s
            .SetProperty(v => v.SourcesCsv, "Intune,PushAgent").SetProperty(v => v.GridHash, (string?)null)));
        await p.QueryAsync(db => db.Integrations.Where(i => i.Id == "intune").ExecuteUpdateAsync(s => s.SetProperty(i => i.DryRun, true)));
        var writes = p.Topdesk.Writes.Count;

        await p.Orchestrator.RunAsync("manual");
        var after = await p.QueryAsync(db => db.SoftwareVersions.AsNoTracking().SingleAsync(v => v.Id == version.Id));
        Assert.Equal("PushAgent", after.SourcesCsv);
        Assert.NotNull(after.GridHash);
        Assert.Contains(p.Topdesk.Writes.Skip(writes), w => w.Kind == "grid" && w.Target.StartsWith(version.TopdeskAssetId + "/"));

        // A version nothing reports any more keeps its last known sources: its last writes are held back like the ones before.
        // It has a TOPdesk software asset: a version without one and without installations is removed from the catalog.
        var unreported = Guid.CreateVersion7();
        var oldAsset = await p.Topdesk.CreateAssetAsync(FakeTopdeskClient.SoftwareTemplateId, "unreported 0.0", new Dictionary<string, string?>(), CancellationToken.None);
        await p.QueryAsync(db =>
        {
            db.SoftwareVersions.Add(new SoftwareVersionEntity { Id = unreported, ProductId = version.ProductId, Version = "0.0-unreported", SourcesCsv = "Intune", TopdeskAssetId = oldAsset, CreatedAt = DateTimeOffset.UtcNow });
            return db.SaveChangesAsync();
        });
        await p.Orchestrator.RunAsync("manual");
        Assert.Equal("Intune", await p.QueryAsync(db => db.SoftwareVersions.Where(v => v.Id == unreported).Select(v => v.SourcesCsv).SingleAsync()));
    }

    // ---------------------------------------------------------------- F8

    [Fact]
    public async Task Approving_the_newest_request_does_not_raise_the_acknowledged_agent_alert_again()
    {
        await using var p = await Pipeline.CreateAsync();
        var settings = p.Services.GetRequiredService<SettingsStore>();
        var (rules, notifications, mapping) = (await settings.RulesAsync(), await settings.NotificationsAsync(), await settings.MappingAsync());
        var now = DateTimeOffset.UtcNow;
        var (older, newer) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await p.QueryAsync(db =>
        {
            db.AgentEnrollments.Add(new AgentEnrollmentEntity { Id = older, AgentId = Guid.NewGuid().ToString(), SecretHash = "x", Status = "pending", RequestedAt = now.AddHours(-2), Hostname = "NB-OLDER" });
            db.AgentEnrollments.Add(new AgentEnrollmentEntity { Id = newer, AgentId = Guid.NewGuid().ToString(), SecretHash = "y", Status = "pending", RequestedAt = now.AddHours(-1), Hostname = "NB-NEWER" });
            return db.SaveChangesAsync();
        });
        Task Evaluate() => p.QueryAsync(db => AlertService.EvaluateAsync(db, rules, notifications, mapping, now, default));
        Task<List<AlertEntity>> Alerts() => p.QueryAsync(db => db.Alerts.AsNoTracking().Where(a => a.Type == nameof(AlertType.AgentApprovalPending)).ToListAsync());

        await Evaluate();
        var alert = Assert.Single(await Alerts());
        Assert.Equal("open", alert.Status);
        await p.QueryAsync(db => db.Alerts.Where(a => a.Id == alert.Id).ExecuteUpdateAsync(s => s.SetProperty(a => a.Status, "acknowledged")));

        // The newest request is approved, the older one still waits: the same batch, already acknowledged.
        await p.QueryAsync(db => db.AgentEnrollments.Where(e => e.Id == newer).ExecuteUpdateAsync(s => s.SetProperty(e => e.Status, "approved")));
        await Evaluate();
        alert = Assert.Single(await Alerts());
        Assert.Equal("acknowledged", alert.Status);
        Assert.Contains("NB-OLDER", alert.Details);

        // A new request starts a new alert; the acknowledged one resolves.
        await p.QueryAsync(db =>
        {
            db.AgentEnrollments.Add(new AgentEnrollmentEntity { Id = Guid.CreateVersion7(), AgentId = Guid.NewGuid().ToString(), SecretHash = "z", Status = "pending", RequestedAt = now, Hostname = "NB-NEWEST" });
            return db.SaveChangesAsync();
        });
        await Evaluate();
        var all = await Alerts();
        Assert.Equal("resolved", all.Single(a => a.Id == alert.Id).Status);
        Assert.Equal("open", all.Single(a => a.Id != alert.Id).Status);
    }

    [Fact]
    public async Task The_digest_planned_in_dry_run_is_sent_the_same_day_once_dry_run_is_off()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await using var db = await p.DbFactory.CreateDbContextAsync();
        var now = DateTimeOffset.UtcNow;
        db.Alerts.Add(new AlertEntity
        {
            Id = Guid.NewGuid(), Type = nameof(AlertType.HardwareChange), Title = "digest entry", DedupKey = "hardware:ad:x:y", FirstRaisedAt = now, LastRaisedAt = now,
        });
        var run = new SyncRunEntity { Id = Guid.CreateVersion7(), Job = "test", StartedAt = now };
        db.SyncRuns.Add(run);
        await db.SaveChangesAsync();
        var cfg = await p.Services.GetRequiredService<SettingsStore>().NotificationsAsync() with { DigestHourLocal = 0 };
        Assert.True(cfg.TypeConfig(AlertType.HardwareChange).Digest);
        var dispatcher = p.Services.GetRequiredService<INotificationDispatcher>();
        Task<string> Dispatch(DryRunSettings dry) => dispatcher.DispatchAsync(db, new ActionDispatcher(db, dry, run.Id), p.Topdesk, cfg, now, default);

        // Dry run: the digest is planned, once, and not again in the next run.
        Assert.Contains("1 digest(s)", await Dispatch(new DryRunSettings { Global = true }));
        Assert.Contains("0 digest(s)", await Dispatch(new DryRunSettings { Global = true }));
        Assert.Empty(p.Email.Sent);

        // Dry run switched off the same day: the digest goes out, once.
        Assert.Contains("1 digest(s)", await Dispatch(new DryRunSettings { Global = false }));
        var mail = Assert.Single(p.Email.Sent);
        Assert.Contains("digest entry", mail.TextBody);
        Assert.Contains("0 digest(s)", await Dispatch(new DryRunSettings { Global = false }));
        Assert.Single(p.Email.Sent);
    }

    private sealed record RowVersion(Guid Id, long Xmin);
}

/// <summary>The in-memory TOPdesk with two switches for what a test cannot make it do by itself.</summary>
internal sealed class HookedTopdesk(FakeTopdeskClient inner) : ITopdeskClient
{
    /// <summary>The read by modification date returns nothing, as if no asset had a newer date.</summary>
    public bool HideDelta { get; set; }
    /// <summary>Runs once, at the next read of the templates (the first thing a sync run asks TOPdesk).</summary>
    public Func<Task>? OnTemplates { get; set; }
    /// <summary>The template definitions carry no dropdown options (as some TOPdesk versions answer).</summary>
    public bool NoTemplateOptions { get; set; }
    /// <summary>The dropdown endpoint knows no field.</summary>
    public bool NoDropdownEndpoint { get; set; }
    /// <summary>Dropdown options TOPdesk does not have (yet): left out of the templates and the dropdown endpoint.</summary>
    public HashSet<string> HiddenOptions { get; } = new(StringComparer.Ordinal);

    public async Task<IReadOnlyList<TopdeskTemplate>> GetTemplatesAsync(CancellationToken ct)
    {
        if (OnTemplates is { } hook)
        {
            OnTemplates = null;
            await hook();
        }
        var templates = await inner.GetTemplatesAsync(ct);
        return templates.Select(t => t with
        {
            Fields = t.Fields.Select(f => f with { Options = NoTemplateOptions ? [] : f.Options.Where(o => !HiddenOptions.Contains(o.Id)).ToList() }).ToList(),
        }).ToList();
    }

    public IAsyncEnumerable<TopdeskAsset> GetAssetsAsync(IReadOnlyCollection<string> templateIds, DateTimeOffset? modifiedSince, CancellationToken ct) =>
        HideDelta && modifiedSince is not null ? AsyncEnumerable.Empty<TopdeskAsset>() : inner.GetAssetsAsync(templateIds, modifiedSince, ct);

    public Task<TopFeed.Infrastructure.Integrations.ConnectionTestResult> TestAsync(CancellationToken ct) => inner.TestAsync(ct);
    public Task<TopdeskAsset?> GetAssetAsync(string id, CancellationToken ct) => inner.GetAssetAsync(id, ct);
    public Task UpdateAssetAsync(string id, IReadOnlyDictionary<string, string?> fields, CancellationToken ct) => inner.UpdateAssetAsync(id, fields, ct);
    public Task<string> CreateAssetAsync(string templateId, string name, IReadOnlyDictionary<string, string?> fields, CancellationToken ct, bool keepName = false) => inner.CreateAssetAsync(templateId, name, fields, ct, keepName);
    public Task SetStatusAsync(string id, string status, CancellationToken ct) => inner.SetStatusAsync(id, status, ct);
    public Task DeleteAssetAsync(string id, CancellationToken ct) => inner.DeleteAssetAsync(id, ct);
        public Task ArchiveAssetAsync(string id, string? reasonId, CancellationToken ct) => inner.ArchiveAssetAsync(id, reasonId, ct);
        public Task<IReadOnlyList<(string Id, string Name)>> GetArchivingReasonsAsync(CancellationToken ct) => inner.GetArchivingReasonsAsync(ct);
    public Task<IReadOnlyList<(string Id, string Name)>?> GetDropdownOptionsAsync(string fieldId, CancellationToken ct) =>
        NoDropdownEndpoint ? Task.FromResult<IReadOnlyList<(string Id, string Name)>?>(null) : OptionsAsync(fieldId, ct);

    private async Task<IReadOnlyList<(string Id, string Name)>?> OptionsAsync(string fieldId, CancellationToken ct) =>
        (await inner.GetDropdownOptionsAsync(fieldId, ct))?.Where(o => !HiddenOptions.Contains(o.Id)).ToList();
    public Task<int?> GetTextFieldMaxLengthAsync(string fieldId, CancellationToken ct) => inner.GetTextFieldMaxLengthAsync(fieldId, ct);
    public Task<IReadOnlyList<string>> GetAssetNamesAsync(string fragment, CancellationToken ct) => inner.GetAssetNamesAsync(fragment, ct);
    public Task SetGridAsync(string assetId, string gridFieldId, IReadOnlyList<IReadOnlyDictionary<string, string?>> rows, IReadOnlyList<string>? rowKey, CancellationToken ct) => inner.SetGridAsync(assetId, gridFieldId, rows, rowKey, ct);
        public Task<GridDifference> CompareGridAsync(string assetId, string gridFieldId, IReadOnlyList<IReadOnlyDictionary<string, string?>> rows, IReadOnlyList<string>? rowKey, CancellationToken ct) => inner.CompareGridAsync(assetId, gridFieldId, rows, rowKey, ct);
        public Task<IReadOnlyList<(string Id, string? Name)>?> GetGridColumnsAsync(string assetId, string gridFieldId, CancellationToken ct) => inner.GetGridColumnsAsync(assetId, gridFieldId, ct);
    public Task LinkAsync(string parentId, string childId, CancellationToken ct) => inner.LinkAsync(parentId, childId, ct);
    public Task UnlinkAsync(string parentId, string childId, CancellationToken ct) => inner.UnlinkAsync(parentId, childId, ct);
    public Task<IReadOnlyList<(string Id, string Name)>> GetLinkTypesAsync(CancellationToken ct) => inner.GetLinkTypesAsync(ct);
    public Task<IReadOnlyList<string>> GetLinksAsync(string assetId, string linkTypeId, CancellationToken ct) => inner.GetLinksAsync(assetId, linkTypeId, ct);
    public Task<IReadOnlyList<string>> SetLinksAsync(string assetId, string linkTypeId, IReadOnlyCollection<string> targetIds, CancellationToken ct) => inner.SetLinksAsync(assetId, linkTypeId, targetIds, ct);
    public Task<string> CreateIncidentAsync(TopdeskIncidentRequest request, CancellationToken ct) => inner.CreateIncidentAsync(request, ct);
}
