using TopFeed.Core.Alerts;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace TopFeed.Integration.Tests;

[Collection("pipeline")]
public sealed class ReviewFixTests
{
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
}
