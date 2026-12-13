using TopFeed.Core.Matching;
using Microsoft.EntityFrameworkCore;

namespace TopFeed.Integration.Tests;

[Collection("pipeline")]
public sealed class PipelineTests
{
    [Fact]
    public async Task Dry_run_writes_nothing_and_sends_nothing()
    {
        await using var p = await Pipeline.CreateAsync();
        var r = await p.RunAsync();

        Assert.True(r.DryRun);
        Assert.Empty(p.Topdesk.Writes);
        Assert.Empty(p.Email.Sent);
        var byStatus = await p.QueryAsync(db => db.PlannedActions.GroupBy(a => a.Status).Select(g => new { g.Key, N = g.Count() }).ToListAsync());
        Assert.DoesNotContain(byStatus, s => s.Key is "Executed" or "Failed");
        Assert.Contains(byStatus, s => s.Key == "Planned" && s.N > 0);
        var kinds = await p.QueryAsync(db => db.PlannedActions.Select(a => a.Kind).Distinct().ToListAsync());
        Assert.Contains("TopdeskRelation", kinds);
        Assert.Contains("TopdeskSoftwareAssetCreate", kinds);
        Assert.Contains("Email", kinds);
    }

    [Fact]
    public async Task Second_run_without_source_changes_is_quiet()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var second = await p.RunAsync();

        Assert.Contains("TOPdesk: 145 assets (0 new, 0 changed)", second.Summary);
        Assert.Contains("Devices merged: 0", second.Summary);
        Assert.Equal(0, await p.QueryAsync(db => db.Devices.CountAsync(d => d.Dirty)));
    }

    [Fact]
    public async Task Fake_fleet_scenarios_are_detected()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();

        var alerts = await p.QueryAsync(db => db.Alerts.Select(a => a.Type).ToListAsync());
        Assert.Contains("GhostDevice", alerts);
        Assert.Contains("DeviceInactive", alerts);
        // "In TOPdesk but in no source" waits for the configured days (30 by default) after TopFeed first knew the asset.
        Assert.DoesNotContain("TopdeskOnly", alerts);
        await p.QueryAsync(db => db.Devices.ExecuteUpdateAsync(u => u.SetProperty(d => d.CreatedAt, d => d.CreatedAt.AddDays(-31))));
        await p.RunAsync();
        alerts = await p.QueryAsync(db => db.Alerts.Select(a => a.Type).ToListAsync());
        Assert.Single(alerts, a => a == "TopdeskOnly");
        // Hypervisor → VM relations from vCenter
        Assert.True(await p.QueryAsync(db => db.Relations.CountAsync(r => r.ParentDeviceId != null)) >= 15);
        // Unknown devices are clustered, not linked
        Assert.True(await p.QueryAsync(db => db.UnknownClusters.CountAsync(c => !c.Resolved)) > 0);
    }

    [Fact]
    public async Task Live_run_writes_once_and_then_converges()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var first = await p.RunAsync();
        Assert.False(first.DryRun);
        var writesAfterFirst = p.Topdesk.Writes.Count;
        Assert.True(writesAfterFirst > 0);
        Assert.Equal(0, await p.QueryAsync(db => db.PlannedActions.CountAsync(a => a.Status == "Failed")));
        var mailsAfterFirst = p.Email.Sent.Count;
        Assert.True(mailsAfterFirst > 0); // baseline report

        await p.RunAsync();
        Assert.Equal(writesAfterFirst, p.Topdesk.Writes.Count);
        Assert.Equal(mailsAfterFirst, p.Email.Sent.Count); // baseline is sent once
    }

    [Fact]
    public async Task Manual_unlink_survives_rematching()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var rec = await p.QueryAsync(db => db.SourceRecords.FirstAsync(r => r.Source == "Intune" && r.DeviceId != null && r.MatchMethod == nameof(MatchMethod.Serial)));

        Assert.True((await p.Resolution.UnbindAsync(rec.Id, "test")).Ok);
        await TouchTopdeskAsync(p); // a TOPdesk change sends every unlinked record back to matching
        await p.RunAsync();
        await p.RunAsync();

        var after = await p.QueryAsync(db => db.SourceRecords.FirstAsync(r => r.Id == rec.Id));
        Assert.Null(after.DeviceId);
        Assert.Equal("test", after.BoundBy);
    }

    [Fact]
    public async Task Software_of_an_unlinked_record_leaves_the_device_at_once()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        // A device with agent software and another source, as a PC in AD with the push agent.
        var device = await p.QueryAsync(db => db.Devices
            .Where(d => db.DeviceSoftware.Any(s => s.DeviceId == d.Id && s.Source == "PushAgent")
                        && db.SourceRecords.Any(r => r.DeviceId == d.Id && !r.IsDeleted && r.Source != "PushAgent"))
            .OrderBy(d => d.Id).FirstAsync());
        var otherSources = await p.QueryAsync(db => db.DeviceSoftware.Where(s => s.DeviceId == device.Id && s.Source != "PushAgent").CountAsync());
        var agent = await p.QueryAsync(db => db.SourceRecords.SingleAsync(r => r.DeviceId == device.Id && r.Source == "PushAgent" && !r.IsDeleted));

        Assert.True((await p.Resolution.UnbindAsync(agent.Id, "test")).Ok);
        await p.RunAsync();

        Assert.False(await p.QueryAsync(db => db.DeviceSoftware.AnyAsync(s => s.DeviceId == device.Id && s.Source == "PushAgent")));
        Assert.Equal(otherSources, await p.QueryAsync(db => db.DeviceSoftware.CountAsync(s => s.DeviceId == device.Id)));
        // Nothing in the catalog is left without a device that reports it.
        Assert.False(await p.QueryAsync(db => db.SoftwareVersions.AnyAsync(v => v.TopdeskAssetId == null
            && !db.DeviceSoftware.Any(s => s.VersionId == v.Id) && !db.ClusterSoftware.Any(s => s.VersionId == v.Id))));
    }

    [Fact]
    public async Task Software_counts_devices_whose_status_says_nothing_about_use()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        // TOPdesk's own @status: OPERATIONAL on every asset. One device is inactive.
        var devices = await p.QueryAsync(db => db.Devices.Where(d => d.TopdeskAssetId != "" && !d.TopdeskArchived && db.DeviceSoftware.Any(s => s.DeviceId == d.Id))
            .OrderBy(d => d.Id).Select(d => new { d.Id, d.TopdeskAssetId }).ToListAsync());
        Assert.True(devices.Count > 1);
        foreach (var d in devices) await p.Topdesk.SetStatusAsync(d.TopdeskAssetId, "OPERATIONAL", default);
        await p.Topdesk.SetStatusAsync(devices[0].TopdeskAssetId, "inactive", default);
        await TouchTopdeskAsync(p);
        await p.RunAsync();

        var counted = await p.QueryAsync(db => db.SoftwareVersions.Where(v => v.InstallCount > 0).Select(v => v.Id).ToListAsync());
        Assert.NotEmpty(counted);
        // Each counted version is on a device other than the inactive one, and the inactive one is never counted.
        var onOthers = await p.QueryAsync(db => db.DeviceSoftware.Where(s => s.DeviceId != devices[0].Id).Select(s => s.VersionId).Distinct().ToListAsync());
        Assert.All(counted, v => Assert.Contains(v, onOthers));
        var onlyInactive = await p.QueryAsync(db => db.DeviceSoftware.Where(s => s.DeviceId == devices[0].Id).Select(s => s.VersionId)
            .Where(v => !db.DeviceSoftware.Any(o => o.VersionId == v && o.DeviceId != devices[0].Id)).ToListAsync());
        Assert.All(onlyInactive, v => Assert.DoesNotContain(v, counted));
    }

    [Fact]
    public async Task Manual_link_survives_rematching()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var rec = await p.QueryAsync(db => db.SourceRecords.FirstAsync(r => r.Source == "Intune" && r.DeviceId != null && r.MatchMethod == nameof(MatchMethod.Serial)));
        var other = await p.QueryAsync(db => db.Devices.Where(d => d.Id != rec.DeviceId).OrderBy(d => d.TopdeskName).FirstAsync());

        Assert.True((await p.Resolution.BindAsync(rec.Id, other.Id, "test")).Ok);
        // Force a full re-match with revalidation of every link (as after an identity change elsewhere).
        await p.QueryAsync(db => db.SourceRecords.ExecuteUpdateAsync(s => s.SetProperty(r => r.NeedsMatch, true).SetProperty(r => r.NeedsRevalidation, true)));
        await p.RunAsync();

        var after = await p.QueryAsync(db => db.SourceRecords.FirstAsync(r => r.Id == rec.Id));
        Assert.Equal(other.Id, after.DeviceId);
    }

    [Fact]
    public async Task Dismissed_candidate_is_not_raised_again()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var candidate = await p.QueryAsync(db => db.MatchCandidates.FirstAsync(c => c.Status == "open"));

        Assert.True((await p.Resolution.DismissCandidateAsync(candidate.Id, "test")).Ok);
        await TouchTopdeskAsync(p);
        await p.RunAsync();

        var open = await p.QueryAsync(db => db.MatchCandidates.CountAsync(c => c.SourceRecordEntityId == candidate.SourceRecordEntityId && c.Status == "open"));
        Assert.Equal(0, open);
    }

    private static async Task TouchTopdeskAsync(Pipeline p)
    {
        var id = await p.QueryAsync(db => db.Devices.OrderBy(d => d.TopdeskName).Select(d => d.TopdeskAssetId).FirstAsync());
        await p.Topdesk.UpdateAssetAsync(id, new Dictionary<string, string?> { ["os_version"] = "touched-" + Guid.NewGuid().ToString("N")[..6] }, default);
    }
}
