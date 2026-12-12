using TopFeed.Core.Alerts;
using TopFeed.Core.DryRun;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace TopFeed.Integration.Tests;

[Collection("pipeline")]
public sealed class ReviewFixTests
{
    [Fact]
    public async Task A_review_blocks_live_writes_until_the_same_plan_is_approved()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var settings = p.Services.GetRequiredService<SettingsStore>();
        p.Configuration["Safety:Creates"] = "1";
        Assert.Equal("partial", (await p.Orchestrator.RunAsync("manual")).Status);
        Assert.Empty(p.Topdesk.Writes);
        // The pause holds asset writes only: it is announced, and the alert resolves once the review is approved.
        Assert.True(await p.QueryAsync(db => db.Alerts.AnyAsync(a => a.DedupKey == "review:writes" && a.Status == "open")));
        var review = await settings.GetAsync<WriteReview>("write_review");
        Assert.NotNull(review.Key);
        await settings.ApproveAsync(review, "admin");
        await Assert.ThrowsAsync<InvalidOperationException>(() => settings.ApproveAsync(review, "admin"));
        await p.RunAsync();
        Assert.NotEmpty(p.Topdesk.Writes);
        Assert.Null((await settings.GetAsync<WriteReview>("write_review")).Key);
    }

    [Fact]
    public async Task Approval_does_not_transfer_to_a_different_plan()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        p.Configuration["Safety:Creates"] = "1";
        var settings = p.Services.GetRequiredService<SettingsStore>();
        Assert.Equal("partial", (await p.Orchestrator.RunAsync("manual")).Status);
        var original = await settings.GetAsync<WriteReview>(WriteReview.Setting);
        await settings.ApproveAsync(original, "admin");
        await settings.SetAsync(SettingKeys.DryRun, new DryRunConfig { Global = false, Kinds = [WriteKind.TopdeskFieldUpdate] }, "test");
        Assert.Equal("partial", (await p.Orchestrator.RunAsync("manual")).Status);
        var updated = await settings.GetAsync<WriteReview>(WriteReview.Setting);
        Assert.NotEqual(original.Key, updated.Key);
        Assert.Null(updated.ApprovedUntil);
        Assert.Empty(p.Topdesk.Writes);
    }

    [Fact]
    public async Task Empty_delta_preserves_devices_and_a_full_read_reconciles_scope()
    {
        await using var p = await Pipeline.CreateAsync();
        p.Configuration["Topdesk:IncrementalReads"] = "true";
        await p.RunAsync();
        var count = await p.QueryAsync(db => db.Devices.CountAsync());
        var delta = await p.Orchestrator.RunAsync("scheduled");
        Assert.Contains("TOPdesk incremental read: 0 returned", delta.Summary);
        Assert.Equal(count, await p.QueryAsync(db => db.Devices.CountAsync(d => d.TopdeskReadAt != null)));
        Assert.Equal(count, await p.QueryAsync(db => db.Integrations.Where(i => i.Id == "topdesk").Select(i => i.LastRecordCount).SingleAsync()));

        var settings = p.Services.GetRequiredService<SettingsStore>();
        var mapping = await settings.MappingAsync();
        var smaller = mapping with { HardwareTemplates = mapping.HardwareTemplates.Where(t => t.Key != "computer").ToList() };
        await settings.SetAsync(SettingKeys.TopdeskMapping, smaller, "test");
        Assert.DoesNotContain("incremental read", (await p.Orchestrator.RunAsync("scheduled")).Summary);
        var missing = await p.QueryAsync(db => db.Devices.Where(d => d.TopdeskReadAt == null).Select(d => d.Id).ToListAsync());
        Assert.NotEmpty(missing);
        Assert.False(await p.QueryAsync(db => db.PendingChanges.AnyAsync(c => c.DeviceId != null && missing.Contains(c.DeviceId.Value))));
        await settings.SetAsync(SettingKeys.TopdeskMapping, mapping, "test");
        await p.RunAsync();
        Assert.Equal(count, await p.QueryAsync(db => db.Devices.CountAsync(d => d.TopdeskReadAt != null)));
    }

    [Fact]
    public async Task Empty_full_read_cannot_clear_a_previously_populated_inventory()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var count = await p.QueryAsync(db => db.Devices.CountAsync());
        var settings = p.Services.GetRequiredService<SettingsStore>();
        await settings.SetAsync(SettingKeys.TopdeskMapping, new TopdeskMappingConfig { HardwareTemplates = [] }, "test");
        Assert.Equal("failed", (await p.Orchestrator.RunAsync("manual")).Status);
        Assert.Equal(count, await p.QueryAsync(db => db.Devices.CountAsync(d => d.TopdeskReadAt != null)));
    }

    [Fact]
    public async Task Large_drop_in_installations_stops_publication()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        var writes = p.Topdesk.Writes.Count;
        await p.QueryAsync(db => db.DeviceSoftware.ExecuteDeleteAsync());
        var result = await p.Orchestrator.RunAsync("manual");
        Assert.Equal("partial", result.Status);
        Assert.Contains("Writes paused", result.Summary);
        Assert.Equal(writes, p.Topdesk.Writes.Count);
        Assert.Equal("partial", (await p.Orchestrator.RunAsync("manual")).Status);
        Assert.Equal(writes, p.Topdesk.Writes.Count);
    }

    [Fact]
    public async Task Grouped_notifications_keep_held_sources_and_partly_delivered_alerts_separate()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await using var db = await p.DbFactory.CreateDbContextAsync();
        var now = DateTimeOffset.UtcNow;
        AlertEntity Add(string source, string title, string? sent = null)
        {
            var a = new AlertEntity { Id = Guid.NewGuid(), Type = nameof(AlertType.MatchConflict), Baseline = true,
                Title = title, DedupKey = $"conflict:{source}:{title}", SentChannels = sent, FirstRaisedAt = now, LastRaisedAt = now };
            db.Alerts.Add(a);
            return a;
        }
        var held = Add("intune", "held entry");
        var retry = Add("ad", "retry entry", "Email");
        var fresh = Add("ad", "fresh entry");
        var run = new SyncRunEntity { Id = Guid.CreateVersion7(), Job = "test", StartedAt = DateTimeOffset.UtcNow };
        db.SyncRuns.Add(run);
        await db.SaveChangesAsync();
        var cfg = await p.Services.GetRequiredService<SettingsStore>().NotificationsAsync();
        cfg.Types[AlertType.MatchConflict] = new AlertTypeConfig { Channel = AlertChannel.Both };
        var actions = new ActionDispatcher(db, new DryRunSettings { Global = false, Integrations = new HashSet<string> { "intune" } }, run.Id);
        await p.Services.GetRequiredService<INotificationDispatcher>().DispatchAsync(db, actions, p.Topdesk, cfg, now, default);
        var email = Assert.Single(p.Email.Sent);
        Assert.Contains(fresh.Title, email.TextBody);
        Assert.DoesNotContain(retry.Title, email.TextBody);
        Assert.DoesNotContain(held.Title, email.TextBody);
        Assert.Null(held.LastSentAt);
        Assert.NotNull(retry.LastSentAt);
        Assert.NotNull(fresh.LastSentAt);
    }

    [Fact]
    public async Task History_retention_is_opt_in_and_only_runs_on_the_live_schedule()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var first = await p.RunAsync();
        var old = DateTimeOffset.UtcNow.AddDays(-40);
        await p.QueryAsync(db => db.SyncRuns.ExecuteUpdateAsync(s => s.SetProperty(r => r.FinishedAt, old)));
        await p.QueryAsync(db => db.PlannedActions.ExecuteUpdateAsync(s => s.SetProperty(a => a.CreatedAt, old)));
        await p.QueryAsync(db => db.FieldHistory.ExecuteUpdateAsync(s => s.SetProperty(h => h.At, old)));
        await p.Orchestrator.RunAsync("scheduled");
        Assert.True(await p.QueryAsync(db => db.SyncRuns.AnyAsync(r => r.Id == first.RunId)));
        p.Configuration["Safety:HistoryDays"] = "30";
        await p.RunAsync();
        Assert.True(await p.QueryAsync(db => db.PlannedActions.AnyAsync(a => a.RunId == first.RunId)));
        Assert.Equal("ok", (await p.Orchestrator.RunAsync("scheduled")).Status);
        Assert.False(await p.QueryAsync(db => db.SyncRuns.AnyAsync(r => r.Id == first.RunId)));
        Assert.False(await p.QueryAsync(db => db.PlannedActions.AnyAsync(a => a.RunId == first.RunId)));
        Assert.False(await p.QueryAsync(db => db.FieldHistory.AnyAsync(h => h.At == old)));
        Assert.True(await p.QueryAsync(db => db.ConfigAudit.AnyAsync()));
    }

    [Fact]
    public async Task Rejecting_a_conflict_unlinks_and_pins_the_record()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var candidate = new MatchCandidateEntity { Id = Guid.NewGuid(), Outcome = "Conflict", CreatedAt = DateTimeOffset.UtcNow };
        await using (var db = await p.DbFactory.CreateDbContextAsync())
        {
            var record = await db.SourceRecords.FirstAsync(r => r.DeviceId != null && !r.IsWeakLink);
            candidate.SourceRecordEntityId = record.Id;
            record.MatchOutcome = "Conflict";
            db.MatchCandidates.Add(candidate);
            await db.SaveChangesAsync();
        }
        Assert.True((await p.Resolution.DismissCandidateAsync(candidate.Id, "admin")).Ok);
        await p.QueryAsync(db => db.SourceRecords.Where(r => r.Id == candidate.SourceRecordEntityId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.NeedsMatch, true)));
        await p.RunAsync();
        var after = await p.QueryAsync(db => db.SourceRecords.SingleAsync(r => r.Id == candidate.SourceRecordEntityId));
        Assert.Null(after.DeviceId);
        Assert.Equal("Unmatched", after.MatchOutcome);
        Assert.Equal(MatchingService.IdentityOf(after), after.ManualIdentityHash);
    }

    [Fact]
    public async Task Out_of_order_reports_do_not_roll_back_inventory()
    {
        await using var p = await Pipeline.CreateAsync();
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        foreach (var t in new[] { now, now.AddDays(-1) })
        {
            await using var db = await p.DbFactory.CreateDbContextAsync();
            var payload = new PushPayload { AgentId = id, Hostname = "NB-1", CollectedAt = t };
            db.IngestQueue.Add(new IngestQueueEntity { Id = Guid.NewGuid(), AgentId = id.ToString(),
                ReceivedAt = now, CollectedAt = t, PayloadJson = Json.Write(payload) });
            await db.SaveChangesAsync();
            Assert.Equal(t == now ? 1 : 0, await PushIngest.ProcessQueueAsync(db, new(), now, default));
        }
    }

    [Fact]
    public async Task Conflicted_device_cannot_publish()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var id = await p.QueryAsync(db => db.PendingChanges.Where(x => x.Kind == "TopdeskFieldUpdate").Select(x => x.DeviceId).FirstAsync());
        await p.QueryAsync(db => db.SourceRecords.Where(r => r.DeviceId == id)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.MatchOutcome, "Conflict")));
        // A conflict holds the device while its decision is open.
        await using (var db = await p.DbFactory.CreateDbContextAsync())
        {
            foreach (var record in await db.SourceRecords.Where(r => r.DeviceId == id).Select(r => r.Id).ToListAsync())
                db.MatchCandidates.Add(new MatchCandidateEntity { Id = Guid.NewGuid(), SourceRecordEntityId = record, Outcome = "Conflict", CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        await p.QueryAsync(db => db.Devices.Where(d => d.Id == id).ExecuteUpdateAsync(s => s.SetProperty(d => d.Dirty, true)));
        await p.RunAsync();
        Assert.False(await p.QueryAsync(db => db.PendingChanges.AnyAsync(x => x.DeviceId == id)));
    }

    [Fact]
    public async Task Daily_remerge_runs_again_once_a_day_even_with_frequent_successful_runs()
    {
        await using var p = await Pipeline.CreateAsync();
        var first = await p.RunAsync();
        Assert.Contains("Daily re-merge", first.Summary);
        var second = await p.RunAsync();
        Assert.DoesNotContain("Daily re-merge", second.Summary);
        Assert.Contains("Devices merged: 0", second.Summary);

        // A day later (earlier "ok" runs exist, which used to block the re-merge forever).
        await p.QueryAsync(async db =>
        {
            var s = await db.Settings.SingleAsync(x => x.Key == SyncOrchestrator.RemergeStateKey);
            s.ValueJson = Json.Write(new { LastRemerge = DateTimeOffset.UtcNow.AddHours(-25) });
            return await db.SaveChangesAsync();
        });
        var third = await p.RunAsync();
        Assert.Contains("Daily re-merge", third.Summary);
        Assert.DoesNotContain("Devices merged: 0", third.Summary);
        Assert.Equal(0, await p.QueryAsync(db => db.Devices.CountAsync(d => d.Dirty)));
    }

    [Fact]
    public async Task Ingest_queue_is_drained_completely_in_batches()
    {
        await using var p = await Pipeline.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        await p.QueryAsync(async db =>
        {
            for (var i = 0; i < 1100; i++)
            {
                var payload = new PushPayload
                {
                    AgentId = Guid.NewGuid(), CollectedAt = now.AddMinutes(-5), Hostname = $"BULK-{i:0000}", SerialNumber = $"BULK{i:0000}",
                    Os = new PushOs("Windows", "Windows 11 Pro", "10.0.26100", null),
                };
                db.IngestQueue.Add(new IngestQueueEntity
                {
                    Id = Guid.CreateVersion7(), AgentId = payload.AgentId.ToString(), CollectedAt = payload.CollectedAt,
                    ReceivedAt = now.AddSeconds(-1100 + i), PayloadJson = Json.Write(payload),
                });
            }
            return await db.SaveChangesAsync();
        });

        var processed = await p.QueryAsync(db => PushIngest.ProcessQueueAsync(db, new TopFeed.Core.Matching.MatchSettings(), now, default));
        Assert.Equal(1100, processed);
        Assert.Equal(0, await p.QueryAsync(db => db.IngestQueue.CountAsync(q => q.Status == "pending")));
    }

    [Fact]
    public void Nested_payload_fields_are_validated()
    {
        var ok = new PushPayload { AgentId = Guid.NewGuid(), CollectedAt = DateTimeOffset.UtcNow, Hostname = "PC-1" };
        Assert.Empty(PushIngest.Validate(ok));

        var bad = ok with
        {
            Os = new PushOs("Windows", new string('x', 500), null, null),
            Hardware = new PushHardware("cpu", 8192, [new PushDisk(new string('d', 300), 512, "ssd")]),
            NetworkAdapters = [new PushAdapter("00:11:22:33:44:55", "ethernet", "pci", true, null, [new string('1', 100)])],
            Software = [new PushSoftware(new string('s', 400), "1.0", null, "machine", null, null, null), new PushSoftware("", null, null, null, null, null, null)],
            Security = new PushSecurity(new string('b', 5000), "enabled", null, null),
            Identity = new PushIdentity(new string('e', 100), null, null, null, null, null, null),
        };
        var errors = PushIngest.Validate(bad);
        Assert.Contains("Os.Name", errors.Keys);
        Assert.Contains("Hardware.Disks[0].Model", errors.Keys);
        Assert.Contains("NetworkAdapters[0].Ips[0]", errors.Keys);
        Assert.Contains("Software[0].Name", errors.Keys);
        Assert.Contains("Software[1].Name", errors.Keys);
        Assert.Contains("Security.Bitlocker", errors.Keys);
        Assert.Contains("Identity.EntraDeviceId", errors.Keys);
    }

    [Fact]
    public async Task Manual_edit_in_topdesk_is_kept_and_raises_manual_change_conflict()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var settings = p.Services.GetRequiredService<SettingsStore>();
        var n = await settings.GetAsync<NotificationConfig>(SettingKeys.Notifications);
        n.Types[AlertType.ManualChangeConflict] = n.Types[AlertType.ManualChangeConflict] with { Enabled = true };
        await settings.SetAsync(SettingKeys.Notifications, n, "test");
        await p.RunAsync();

        // A field TopFeed wrote, changed by a human in TOPdesk afterwards.
        var pushed = await p.QueryAsync(db => db.PushedState.OrderBy(x => x.TopdeskAssetId).ThenBy(x => x.FieldId).FirstAsync());
        await p.Topdesk.UpdateAssetAsync(pushed.TopdeskAssetId, new Dictionary<string, string?> { [pushed.FieldId] = "edited by hand" }, default);
        var writesBefore = p.Topdesk.Writes.Count;
        await p.RunAsync();

        var device = await p.QueryAsync(db => db.Devices.SingleAsync(d => d.TopdeskAssetId == pushed.TopdeskAssetId));
        Assert.NotNull(device.ManualConflictsJson);
        Assert.DoesNotContain(p.Topdesk.Writes.Skip(writesBefore), w => w.Payload.TryGetValue(pushed.FieldId, out var v) && v != "edited by hand");
        var alert = await p.QueryAsync(db => db.Alerts.SingleAsync(a => a.Type == nameof(AlertType.ManualChangeConflict)));
        Assert.Equal(device.Id, alert.DeviceId);
        Assert.Contains("edited by hand", alert.Details);
    }

    [Fact]
    public async Task Deleted_asset_frees_its_records()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var device = await p.QueryAsync(db => db.Devices.Where(d => db.SourceRecords.Any(r => r.DeviceId == d.Id && !r.IsDeleted))
            .Select(d => new { d.Id, d.TopdeskAssetId }).FirstAsync());
        var records = await p.QueryAsync(db => db.SourceRecords.Where(r => r.DeviceId == device.Id && !r.IsDeleted).Select(r => r.Id).ToListAsync());
        Assert.True(p.Topdesk.RemoveAsset(device.TopdeskAssetId));
        await p.RunAsync();
        Assert.Null(await p.QueryAsync(db => db.Devices.Where(d => d.Id == device.Id).Select(d => d.TopdeskReadAt).SingleAsync()));
        Assert.False(await p.QueryAsync(db => db.SourceRecords.AnyAsync(r => records.Contains(r.Id) && r.DeviceId == device.Id)));
    }

    [Fact]
    public async Task A_read_that_misses_a_large_share_of_the_assets_fails()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var assets = await p.QueryAsync(db => db.Devices.OrderBy(d => d.TopdeskAssetId).Select(d => d.TopdeskAssetId).ToListAsync());
        Assert.True(assets.Count >= 20);
        foreach (var id in assets.Take(assets.Count / 2)) p.Topdesk.RemoveAsset(id);
        Assert.Equal("failed", (await p.Orchestrator.RunAsync("manual")).Status);
        Assert.Equal(assets.Count, await p.QueryAsync(db => db.Devices.CountAsync(d => d.TopdeskReadAt != null)));
        p.Configuration["Safety:AbsentPercent"] = "100";
        await p.RunAsync();
        Assert.Equal(assets.Count - assets.Count / 2, await p.QueryAsync(db => db.Devices.CountAsync(d => d.TopdeskReadAt != null)));
    }

    [Fact]
    public async Task A_conflict_without_an_open_decision_is_matched_again()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var id = await p.QueryAsync(db => db.SourceRecords.Where(r => r.DeviceId != null && !r.IsWeakLink && r.ManualIdentityHash == null).Select(r => r.Id).FirstAsync());
        await p.QueryAsync(db => db.SourceRecords.Where(r => r.Id == id).ExecuteUpdateAsync(s => s.SetProperty(r => r.MatchOutcome, "Conflict")));
        await p.RunAsync();
        var outcome = await p.QueryAsync(db => db.SourceRecords.Where(r => r.Id == id).Select(r => r.MatchOutcome).SingleAsync());
        Assert.True(outcome != "Conflict" || await p.QueryAsync(db => db.MatchCandidates.AnyAsync(c => c.SourceRecordEntityId == id && c.Status == "open")));
    }

    [Fact]
    public async Task Approval_covers_a_changed_plan_that_is_not_larger()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        p.Configuration["Safety:Creates"] = "1";
        var settings = p.Services.GetRequiredService<SettingsStore>();
        Assert.Equal("partial", (await p.Orchestrator.RunAsync("manual")).Status);
        var review = await settings.GetAsync<WriteReview>(WriteReview.Setting);
        await settings.ApproveAsync(review, "admin");

        // Someone edits a field in TOPdesk before the approved run: the plan is no longer the one that was shown.
        var change = await p.QueryAsync(db => db.PendingChanges.Where(c => c.Kind == "TopdeskFieldUpdate").OrderBy(c => c.Target).FirstAsync());
        var field = Json.Read<Dictionary<string, string?>>(change.After!).Keys.First();
        await p.Topdesk.UpdateAssetAsync(change.Target, new Dictionary<string, string?> { [field] = "edited by hand" }, default);
        var before = p.Topdesk.Writes.Count;

        await p.Orchestrator.RunAsync("manual");
        Assert.Null((await settings.GetAsync<WriteReview>(WriteReview.Setting)).Key);
        Assert.True(p.Topdesk.Writes.Count > before);
        Assert.True(await p.QueryAsync(db => db.Alerts.AnyAsync(a => a.DedupKey == "review:writes" && a.Status == "resolved")));
    }

    [Fact]
    public async Task Approving_the_review_accepts_an_empty_source()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var settings = p.Services.GetRequiredService<SettingsStore>();
        await p.RunAsync();
        Task<int> Active() => p.QueryAsync(db => db.SourceRecords.CountAsync(r => r.IntegrationId == "splashtop" && !r.IsDeleted));
        Task<IntegrationEntity> Source() => p.QueryAsync(db => db.Integrations.AsNoTracking().SingleAsync(i => i.Id == "splashtop"));
        var records = await Active();
        Assert.True(records > 0);

        p.EmptySources.Add("splashtop");
        var held = await p.Orchestrator.RunAsync("manual");
        Assert.Contains("Writes paused", held.Summary);
        Assert.StartsWith("Empty snapshot", (await Source()).LastError);
        Assert.Equal(records, await Active());
        // Without an approval the source keeps failing and its records stay.
        await p.Orchestrator.RunAsync("manual");
        Assert.StartsWith("Empty snapshot", (await Source()).LastError);
        Assert.Equal(records, await Active());

        var review = await settings.GetAsync<WriteReview>(WriteReview.Setting);
        Assert.Contains("splashtop", review.EmptySources());
        await settings.ApproveAsync(review, "admin");
        var accepted = await p.Orchestrator.RunAsync("manual");
        Assert.Contains("splashtop: empty result accepted", accepted.Summary);
        Assert.Null((await Source()).LastError);
        Assert.Equal(0, (await Source()).LastRecordCount);
        Assert.Null((await settings.GetAsync<WriteReview>(WriteReview.Setting)).Key);

        // The following runs take the empty source as it is: no new review, and the records go.
        await p.Orchestrator.RunAsync("manual");
        await p.Orchestrator.RunAsync("manual");
        Assert.Null((await Source()).LastError);
        Assert.Equal(0, await Active());
        Assert.Null((await settings.GetAsync<WriteReview>(WriteReview.Setting)).Key);
    }

    [Fact]
    public async Task Global_dry_run_accepts_the_second_empty_pull()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        p.EmptySources.Add("splashtop");
        Task<string?> Error() => p.QueryAsync(db => db.Integrations.Where(i => i.Id == "splashtop").Select(i => i.LastError).SingleAsync());
        await p.Orchestrator.RunAsync("manual");
        Assert.StartsWith("Empty snapshot", await Error());
        Assert.Contains("splashtop: empty result accepted", (await p.Orchestrator.RunAsync("manual")).Summary);
        Assert.Null(await Error());
        // The loss is remembered: the first live preview asks for a review.
        Assert.Equal("dry", (await p.Services.GetRequiredService<SettingsStore>().GetAsync<WriteReview>(WriteReview.Setting)).Key);
    }
}
